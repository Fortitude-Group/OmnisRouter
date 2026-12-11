using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows.Forms;
using OmnisRouter.ClientLink;
using OmnisRouter.Collect;
using OmnisRouter.LocalProxy;

namespace OmnisRouter.Tray;

/// <summary>
/// The tray application: hosts the shared <see cref="CollectEngine"/> in the user's session, drives
/// the icon/tooltip/popup from its status, and supervises it (restart on failure) so it behaves like
/// a managed background agent without a session-0 service. All collection logic lives in the engine;
/// this only renders status and wires menu actions.
/// </summary>
internal sealed class TrayContext : ApplicationContext
{
    private readonly SynchronizationContext _ui;
    private readonly NotifyIcon _notify;
    private readonly ToolStripMenuItem _pauseResume;
    private readonly ToolStripMenuItem _routerToggle;
    private readonly ToolStripMenuItem _getVigil;
    private readonly ToolStripMenuItem _checkUpdates;
    private readonly System.Windows.Forms.Timer _updateTimer;
    private readonly StatusPopup _popup;
    private readonly RollingFileLog _log;
    private readonly RouterController _router;

    // The live set of sources excluded from collection because they are connected to the proxy (US4).
    // The engine reads it each tick, so updating it (on connect/disconnect) takes effect without a
    // restart. Thread-safe: the engine reads on its watch loop while the tray updates on the UI thread.
    // Holds ClientKind names (e.g. "ClaudeCode"), matching OmnisRouter.Collect.CollectSource.
    private readonly ExcludedClientsSet _routedClients = new();

    // Guards the "router failed, revert connected apps?" prompt so it asks once per failure, not every
    // status tick. Reset when the router recovers or is turned off.
    private bool _offeredRevertForFailure;

    private CollectConfig? _config;
    private HttpReceiptSink? _sink;
    private CollectEngine? _engine;
    private Task? _supervisor;
    private CancellationTokenSource _cts = new();
    private CollectionStatus _last = new();
    private RouterStatus _lastRouter = new(RouterProcessState.Off, 0);
    private RegisteredWaitHandle? _showRegistration;
    private bool _disposed;

    // The update check (one anonymous GET of the latest GitHub release a minute after start, then daily).
    // Downloads get a long timeout because the MSI bundles the router and its embedder model.
    private static readonly HttpClient UpdateHttp = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly TimeSpan FirstUpdateCheck = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(24);
    private ReleaseInfo? _availableUpdate;
    private Version? _notifiedUpdate;
    private bool _updating;

    public TrayContext()
    {
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _popup = new StatusPopup();
        _popup.FixesChanged = OnFixesChanged;
        _popup.UpdateRequested = OfferUpdate;
        _router = new RouterController(_ui, BuildReportEnvironment);
        _router.StatusChanged += (_, status) => OnRouterStatusChanged(status);

        _config = CollectConfig.Load();
        _log = new RollingFileLog(RollingFileLog.DefaultDir, _config?.LogMaxBytes ?? 1_048_576, _config?.LogMaxFiles ?? 3);

        _pauseResume = new ToolStripMenuItem("Pause", null, (_, _) => TogglePause());
        _routerToggle = new ToolStripMenuItem("Local router proxy", null, (_, _) => OnToggleRouter()) { CheckOnClick = false };
        var menu = new ContextMenuStrip();
        menu.Items.Add(_pauseResume);
        menu.Items.Add(new ToolStripMenuItem("Open dashboard", null, (_, _) => OpenUrl(_config?.Endpoint)));
        // Only while OmnisVigil isn't connected (set when the menu opens). Tagged utm_medium=tray.
        _getVigil = new ToolStripMenuItem("Get OmnisVigil (free for one person)…", null, (_, _) => OpenUrl(VigilLinks.Signup(VigilLinks.Tray)));
        menu.Items.Add(_getVigil);
        menu.Items.Add(new ToolStripMenuItem("Open logs", null, (_, _) => OpenLogs()));
        menu.Items.Add(new ToolStripMenuItem("Clear logs", null, (_, _) => _log.Clear()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_routerToggle);
        menu.Items.Add(new ToolStripMenuItem("Provider keys…", null, (_, _) => OnProviderKeys()));
        menu.Items.Add(new ToolStripMenuItem("Models…", null, (_, _) => OnModels()));
        menu.Items.Add(new ToolStripMenuItem("Connect an app…", null, (_, _) => OnConnectApp()));
        menu.Items.Add(new ToolStripMenuItem("Router settings…", null, (_, _) => OnRouterSettings()));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Settings…", null, (_, _) => OnSettings()));
        _checkUpdates = new ToolStripMenuItem("Check for updates…", null, (_, _) => OnCheckUpdatesClicked());
        menu.Items.Add(_checkUpdates);
        menu.Items.Add(new ToolStripMenuItem("Quit", null, (_, _) => Quit()));
        menu.Opening += (_, _) =>
        {
            _pauseResume.Text = _engine?.Status.State == CollectState.Paused ? "Resume" : "Pause";
            _pauseResume.Visible = VigilConnected;   // nothing to pause when nothing is being collected
            _routerToggle.Checked = _router.Enabled;
            _getVigil.Visible = !VigilConnected;
            _routerToggle.Text = _router.Status.State switch
            {
                RouterProcessState.Starting => "Local router proxy (starting…)",
                RouterProcessState.Error => "Local router proxy (error)",
                RouterProcessState.Running when _router.ProviderKeyCount == 0 => "Local router proxy (no key set)",
                _ => "Local router proxy",
            };
        };

        _notify = new NotifyIcon
        {
            Icon = TrayIcons.For(CollectState.Idle, RouterProcessState.Off),
            Text = "OmnisRouter",
            Visible = true,
            ContextMenuStrip = menu,
        };
        _notify.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                _popup.Toggle(_last, _lastRouter, _config?.Endpoint ?? CollectConfig.DefaultEndpoint, RoutingHasKeys, ConnectedClientCount, VigilConnected);
            }
        };

        // Configured? Start. Otherwise onboard, then start if the user saved.
        if (_config is null || _config.Validate() is not null)
        {
            if (ShowSetupDialog())
            {
                StartEngine();
            }
            else
            {
                _notify.Text = "OmnisRouter · not configured";
            }
        }
        else
        {
            StartEngine();
        }

        // US1 scenario 4: come back in the same on/off state the proxy was in at last quit.
        RestoreRouterAtStartup();

        // Look for a newer release a minute after start, then once a day. An unstamped local build
        // (0.0.0) never checks by itself; "Check for updates…" still works there.
        _notify.BalloonTipClicked += (_, _) => OfferUpdate();
        _updateTimer = new System.Windows.Forms.Timer { Interval = (int)FirstUpdateCheck.TotalMilliseconds };
        _updateTimer.Tick += async (_, _) =>
        {
            _updateTimer.Interval = (int)UpdateCheckInterval.TotalMilliseconds;
            await CheckForUpdatesAsync(manual: false);
        };
        if (!UpdateCheck.IsDevBuild(AppVersion.Display))
        {
            _updateTimer.Start();
        }
    }

    private async void OnCheckUpdatesClicked()
    {
        if (_availableUpdate is not null)
        {
            OfferUpdate();
            return;
        }

        await CheckForUpdatesAsync(manual: true);
    }

    // Ask GitHub for the latest release. When it's newer, light up the popup line and the menu item, and
    // (once per version, on the automatic check) show a notification. A manual check always answers.
    private async Task CheckForUpdatesAsync(bool manual)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var latest = await UpdateCheck.GetLatestAsync(UpdateHttp, AppVersion.Display, cts.Token);
        if (_disposed)
        {
            return;
        }

        if (latest is null)
        {
            _log.Info("update check: no answer from GitHub");
            if (manual)
            {
                MessageBox.Show("Couldn't reach GitHub to check for updates. Try again in a bit.", "OmnisRouter", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            return;
        }

        if (!UpdateCheck.IsNewer(latest, AppVersion.Display))
        {
            _log.Info($"update check: up to date ({AppVersion.Display}, latest {latest.Tag})");
            if (manual)
            {
                MessageBox.Show($"You're on the latest version ({AppVersion.Display}).", "OmnisRouter", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            return;
        }

        _log.Info($"update check: {latest.Tag} is available (running {AppVersion.Display})");
        _availableUpdate = latest;
        var shown = latest.Version.ToString(3);
        _checkUpdates.Text = $"Update to {shown}…";
        _popup.SetUpdateAvailable(shown);

        if (manual)
        {
            OfferUpdate();
        }
        else if (_notifiedUpdate != latest.Version)
        {
            _notifiedUpdate = latest.Version;
            _notify.ShowBalloonTip(10_000, $"OmnisRouter {shown} is out", "Click here, or use \"Update\" in the tray menu, to install it.", ToolTipIcon.Info);
        }
    }

    // Offer the available update. From the MSI's own install folder: download the new MSI, check its
    // SHA-256 against the one GitHub published, and run it. The installer closes the tray and router,
    // upgrades in place and offers to start it again; cancelling leaves this version running. Any other
    // build (zip, dev) can't be upgraded in place, so it gets the release page instead.
    private async void OfferUpdate()
    {
        var release = _availableUpdate;
        if (release is null || _updating)
        {
            return;
        }

        var shown = release.Version.ToString(3);
        if (!UpdateCheck.IsMsiInstall(Environment.ProcessPath, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)))
        {
            if (MessageBox.Show(
                    $"OmnisRouter {shown} is out (you have {AppVersion.Display}).\n\nThis copy wasn't installed with the "
                        + "Windows installer, so it can't update itself. Open the release page?",
                    "OmnisRouter update",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Information) == DialogResult.Yes)
            {
                OpenUrl(release.PageUrl);
            }

            return;
        }

        var answer = MessageBox.Show(
            $"OmnisRouter {shown} is out (you have {AppVersion.Display}).\n\nDownload and install it now? The installer "
                + "closes OmnisRouter while it updates, then offers to start it again. Your settings, keys and "
                + "connected apps stay as they are.\n\nNo opens the release notes instead.",
            "OmnisRouter update",
            MessageBoxButtons.YesNoCancel,
            MessageBoxIcon.Information);

        if (answer == DialogResult.No)
        {
            OpenUrl(release.PageUrl);
            return;
        }

        if (answer != DialogResult.Yes)
        {
            return;
        }

        _updating = true;
        _checkUpdates.Text = $"Downloading {shown}…";
        _checkUpdates.Enabled = false;
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "OmnisRouter-update");
            var msi = await UpdateCheck.DownloadMsiAsync(UpdateHttp, release, dir);
            _log.Info($"update: downloaded and verified {release.Tag}, starting the installer");
            Process.Start(new ProcessStartInfo("msiexec.exe", $"/i \"{msi}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException
                                       or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _log.Error($"update failed: {ex.Message.Split('\n')[0]}");
            MessageBox.Show($"The update didn't install: {ex.Message}\n\nYou can get it from the release page instead.", "OmnisRouter update", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _updating = false;
            _checkUpdates.Enabled = true;
            _checkUpdates.Text = $"Update to {shown}…";
        }
    }

    /// <summary>Watch the cross-instance event so a second launch surfaces this instance's popup (FR-005).</summary>
    public void ListenForShowRequests(EventWaitHandle handle) =>
        _showRegistration = ThreadPool.RegisterWaitForSingleObject(
            handle,
            (_, _) => _ui.Post(_ =>
            {
                if (!_disposed)
                {
                    _popup.ShowAt(_last, _lastRouter, _config?.Endpoint ?? CollectConfig.DefaultEndpoint, RoutingHasKeys, ConnectedClientCount, VigilConnected);
                }
            }, null),
            state: null,
            Timeout.Infinite,
            executeOnlyOnce: false);

    private void StartEngine()
    {
        if (_config is null || !_config.TryResolveKey(out var key))
        {
            return;
        }

        // Make sure the login task exists so a reinstall or an existing-config first run auto-starts.
        var exe = Environment.ProcessPath;
        if (exe is not null && !LoginTask.IsRegistered())
        {
            LoginTask.Register(exe);
        }

        // Exclude any client already connected to the proxy from collection before the engine's
        // backfill runs, so routed traffic is not double-counted from the first tick (US4).
        RefreshRoutedClients();

        _sink = new HttpReceiptSink(_config.Endpoint, key);
        _log.Info($"starting: endpoint={_config.Endpoint} root={_config.ResolveRoot()}");
        _supervisor = Task.Run(() => SuperviseAsync(_cts.Token));
    }

    private async Task SuperviseAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var engine = new CollectEngine(_config!.ToEngineOptions(_routedClients), _sink!, _config.Endpoint, log: _log);
            engine.Emitted += e => Apply(e.Status);
            _engine = engine;
            if (_config.Paused)
            {
                engine.Pause();
            }

            try
            {
                await engine.RunAsync(ct).ConfigureAwait(false);
                break;   // watch mode returns only when cancelled
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Error($"engine failed, restarting in 15s: {ex.Message.Split('\n')[0]}");
                Apply(new CollectionStatus { State = CollectState.Error, LastError = ex.Message.Split('\n')[0], Endpoint = _config.Endpoint });
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    // Marshal every status change to the UI thread before touching NotifyIcon/popup.
    private void Apply(CollectionStatus status) => _ui.Post(_ =>
    {
        if (_disposed)
        {
            return;
        }

        _last = status;
        RefreshDisplay();
    }, null);

    // RouterController already marshals onto _ui before raising StatusChanged, so this runs on the
    // UI thread already — no further Post needed (see RouterController's own doc comment).
    private void OnRouterStatusChanged(RouterStatus status)
    {
        if (_disposed)
        {
            return;
        }

        _lastRouter = status;
        var line = status.Message is null ? $"router {status.State}" : $"router {status.State}: {status.Message}";
        if (status.State == RouterProcessState.Error)
        {
            _log.Error(line);
        }
        else
        {
            _log.Info(line);
        }

        RefreshDisplay();
        OfferRevertIfRouterFailed(status);
    }

    // When the router fails while apps are still wired to it, those apps now point at a router that
    // isn't running and will fail every request. Offer to revert them so they fall back to their normal
    // provider. Prompt once per failure episode, and reset when the router is healthy again or off.
    private void OfferRevertIfRouterFailed(RouterStatus status)
    {
        if (status.State != RouterProcessState.Error)
        {
            _offeredRevertForFailure = false;
            return;
        }

        if (_offeredRevertForFailure || _router.ConnectedClients.Count == 0)
        {
            return;
        }

        _offeredRevertForFailure = true;
        var connected = _router.ConnectedClients.Count;
        var answer = MessageBox.Show(
            $"The local router has stopped, so the {connected} app(s) connected to it will fail until it "
                + "is running again.\n\nRevert them to their previous settings now?",
            "Local router proxy",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);

        if (answer == DialogResult.Yes)
        {
            _router.RevertAllClients();
            RefreshRoutedClients();
        }
    }

    // Whether the running router can actually route yet (has a provider key), and how many apps are
    // wired to it. Both keep the mode text/tooltip honest about "running" versus "actually routing".
    private bool RoutingHasKeys => _router.ProviderKeyCount > 0;

    // OmnisVigil counts as connected once a project key is saved and readable for this user.
    private bool VigilConnected => _config is not null && _config.TryResolveKey(out _);

    private int ConnectedClientCount => _router.ConnectedClients.Count;

    private void RefreshDisplay()
    {
        _notify.Icon = TrayIcons.For(_last.State, _lastRouter.State);
        _notify.Text = Truncate(StatusFormat.Tooltip(_last, VigilConnected) + RouterStatusText.TooltipSuffix(_lastRouter.State, RoutingHasKeys, ConnectedClientCount));
        if (_popup.Visible)
        {
            _popup.Update(_last, _lastRouter, RoutingHasKeys, ConnectedClientCount, VigilConnected);
            RefreshCacheHygiene();
        }
    }

    // Fetch the router's content-free cache-hygiene summary and render it in the popup. Fail-open: a
    // stopped or unreachable router yields null, which the popup shows as "not measuring". Never blocks
    // the UI — the fetch runs off the UI thread and marshals the result back.
    private void RefreshCacheHygiene()
    {
        if (!_popup.Visible)
        {
            return;
        }

        // Router running -> show its routed cache hygiene and fix controls. Otherwise (collect-only) show
        // the observed subscription cache-write shadow figure from the engine's status.
        var client = _router.ManagementClient;
        if (_lastRouter.State == RouterProcessState.Running && client is not null)
        {
            _ = FetchCacheHygieneAsync(client);
        }
        else
        {
            _popup.SetCollectCacheHygiene(_last);
            _popup.SetMappedSlots(null);
        }
    }

    private async Task FetchCacheHygieneAsync(RouterManagementClient client)
    {
        CacheHygieneSummaryInfo? summary = null;
        CacheFixStateInfo? fixes = null;
        IReadOnlyDictionary<string, IReadOnlyList<string>>? slots = null;
        try
        {
            summary = await client.GetCacheSummaryAsync().ConfigureAwait(false);
            fixes = await client.GetCacheFixesAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            summary = null;   // fail-open
            fixes = null;
        }

        // Slots in their own try so a failure here leaves the cache-hygiene line as it is.
        try
        {
            slots = await client.GetSlotsAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            slots = null;
        }

        _ui.Post(_ =>
        {
            if (!_disposed && _popup.Visible)
            {
                _popup.SetCacheHygiene(summary, VigilConnected);
                _popup.SetFixState(fixes);
                _popup.SetMappedSlots(slots);
            }
        }, null);
    }

    // The user toggled a fix in the popup: set it on the router and reflect the resulting (policy-resolved)
    // state. Fail-open: a stopped or unreachable router leaves the toggle as-is on the next refresh.
    private async void OnFixesChanged(IReadOnlyList<string> enabled)
    {
        var client = _router.ManagementClient;
        if (client is null)
        {
            return;
        }

        try
        {
            var state = await client.SetCacheFixesAsync(enabled).ConfigureAwait(false);
            _ui.Post(_ =>
            {
                if (!_disposed && _popup.Visible)
                {
                    _popup.SetFixState(state);
                }
            }, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // fail-open: the next periodic refresh re-reads the true state
        }
    }

    private async void OnToggleRouter()
    {
        if (_router.Enabled)
        {
            // Turning routing off with apps still wired to it: warn and offer to revert them, so they
            // are not left pointing at a router that is no longer listening (US5 / T044).
            if (!ConfirmDisableWithConnectedClients())
            {
                return;
            }
        }
        else
        {
            // Turning routing on: if there is no OmnisVigil project key yet, offer to capture one so
            // routed spend can be reported to the dashboard (US4 / T040). Declining just leaves the
            // router standalone — routing still works, it simply reports nothing.
            PromptForProjectKeyIfNoneForReporting();
        }

        try
        {
            await _router.ToggleAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            MessageBox.Show($"Local router proxy: {ex.Message}", "OmnisRouter", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // The OmnisVigil reporting environment for the supervised router: enabled with the collector's
    // endpoint and project key when one is set, otherwise empty (router runs standalone). Invoked by
    // RouterController on each start/restart, so a key captured later is picked up next time.
    private IReadOnlyDictionary<string, string> BuildReportEnvironment()
    {
        var env = new Dictionary<string, string>();
        if (_config is not null && _config.TryResolveKey(out var key))
        {
            env["OmnisVigil__Enabled"] = "true";
            env["OmnisVigil__Endpoint"] = _config.Endpoint;
            env["OmnisVigil__ProjectKey"] = key;
        }

        return env;
    }

    // Mirror the persisted connected-clients set into the live exclusion set the engine reads.
    private void RefreshRoutedClients() =>
        _routedClients.Set(_router.ConnectedClients.Select(c => c.Kind.ToString()));

    private async void OnRouterSettings()
    {
        // Show the policy-governed fix state when the router is running (feature 006 endpoint), so the
        // window presents governed fixes honestly. Fail-open: no governance info if the router is down.
        CacheFixStateInfo? governance = null;
        var client = _router.ManagementClient;
        if (client is not null && _router.Status.State == RouterProcessState.Running)
        {
            try
            {
                governance = await client.GetCacheFixesAsync();
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                governance = null;
            }
        }

        using var win = new RouterSettingsWindow(
            _router.Port, _router.EnabledFixes, _router.EmitCacheWaste, _router.Billing, governance);
        if (win.ShowDialog() != DialogResult.OK)
        {
            return;
        }

        try
        {
            // Both are no-ops when nothing changed; each restarts the router only if its own values did.
            await _router.ApplyCacheSettingsAsync(win.EnabledFixes, win.EmitCacheWaste, win.Billing);
            await _router.ChangePortAsync(win.Port);
            RefreshRoutedClients();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            MessageBox.Show($"Local router proxy: {ex.Message}", "OmnisRouter", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // Returns false to abort the toggle (user cancelled). Reverts connected clients when asked.
    private bool ConfirmDisableWithConnectedClients()
    {
        var connected = _router.ConnectedClients.Count;
        if (connected == 0)
        {
            return true;
        }

        var answer = MessageBox.Show(
            $"{connected} app(s) are still connected to the local router and will stop working when it "
                + "turns off.\n\nRevert them now (restore their previous settings)?",
            "Local router proxy",
            MessageBoxButtons.YesNoCancel,
            MessageBoxIcon.Warning);

        switch (answer)
        {
            case DialogResult.Cancel:
                return false;
            case DialogResult.Yes:
                _router.RevertAllClients();
                RefreshRoutedClients();
                break;
        }

        return true;
    }

    private void PromptForProjectKeyIfNoneForReporting()
    {
        if (_config is not null && _config.TryResolveKey(out _))
        {
            return;
        }

        using var win = new SetupWindow(_config ?? CollectConfig.Load() ?? new CollectConfig());
        if (win.ShowDialog() == DialogResult.OK)
        {
            _config = win.Result;
        }
    }

    private async void OnProviderKeys()
    {
        using (var win = new KeysWindow(_router))
        {
            win.ShowDialog();
        }

        // A key may have been added or removed, which changes whether the router can actually route.
        await _router.RefreshKeysAsync();
    }

    private void OnModels()
    {
        using var win = new ModelsWindow(_router);
        win.ShowDialog();
        RefreshCacheHygiene();   // no-op unless the popup is open; then it re-fetches the mapped-slots line
    }

    private void OnConnectApp()
    {
        using var win = new ConnectWindow(_router);
        win.ShowDialog();

        // Connecting/disconnecting a client changes what the collector must exclude (US4). The engine
        // reads the live set each tick, so refreshing it here is enough — no restart needed.
        RefreshRoutedClients();
    }

    private async void RestoreRouterAtStartup()
    {
        try
        {
            await _router.RestoreAtStartupAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            _log.Error($"router restore failed: {ex.Message.Split('\n')[0]}");
        }
    }

    private void TogglePause()
    {
        if (_engine is null || _config is null)
        {
            return;
        }

        if (_engine.Status.State == CollectState.Paused)
        {
            _engine.Resume();
            _config.Paused = false;
        }
        else
        {
            _engine.Pause();
            _config.Paused = true;
        }

        try
        {
            _config.Save();
        }
        catch (IOException)
        {
        }
    }

    private bool ShowSetupDialog()
    {
        using var win = new SetupWindow(_config ?? CollectConfig.Load() ?? new CollectConfig());
        if (win.ShowDialog() != DialogResult.OK)
        {
            return false;
        }

        _config = win.Result;
        return true;
    }

    private async void OnSettings()
    {
        if (!ShowSetupDialog())
        {
            return;
        }

        // Restart cleanly onto the new configuration.
        _cts.Cancel();
        try
        {
            if (_supervisor is not null)
            {
                await _supervisor.ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException)
        {
        }

        _sink?.Dispose();
        _cts = new CancellationTokenSource();
        StartEngine();
    }

    private void OpenLogs()
    {
        var target = File.Exists(_log.ActivePath) ? _log.ActivePath : RollingFileLog.DefaultDir;
        Directory.CreateDirectory(RollingFileLog.DefaultDir);
        OpenUrl(target);
    }

    private static void OpenUrl(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
    }

    private static string Truncate(string s) => s.Length <= 63 ? s : s[..63];

    private void Quit()
    {
        // Apps wired to the local router keep pointing at it after we exit. Offer to revert them so a
        // later failure to bring the router back can't leave them stranded. Cancel aborts the quit.
        if (_router.ConnectedClients.Count > 0)
        {
            var connected = _router.ConnectedClients.Count;
            var answer = MessageBox.Show(
                $"{connected} app(s) are connected to the local router. Revert them to their previous "
                    + "settings before quitting?",
                "OmnisRouter",
                MessageBoxButtons.YesNoCancel,
                MessageBoxIcon.Warning);

            if (answer == DialogResult.Cancel)
            {
                return;
            }

            if (answer == DialogResult.Yes)
            {
                _router.RevertAllClients();
            }
        }

        _cts.Cancel();
        _notify.Visible = false;
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _cts.Cancel();
            _showRegistration?.Unregister(null);
            _updateTimer.Dispose();
            _notify.Dispose();
            _popup.Dispose();
            _sink?.Dispose();
            _router.Dispose();
        }

        base.Dispose(disposing);
    }
}
