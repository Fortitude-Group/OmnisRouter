using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using OmnisRouter.LocalProxy;

namespace OmnisRouter.Tray;

/// <summary>
/// Providers and slot maps (spec 2026-12-11, section 3). Top half: add a provider from a preset,
/// paste its key, test it, refresh its models. Bottom half: an ordered chain of models for each
/// Claude slot. A slot left empty goes to the scorer. Disabled until the router is running.
/// </summary>
internal sealed class ModelsWindow : Form
{
    private const int DialogWidth = 720;
    private static readonly string[] Slots = ["fable", "opus", "sonnet", "haiku"];

    private readonly RouterController _router;
    private readonly TableLayoutPanel _grid;
    private readonly Label _notReady;
    private readonly Label _error;
    private readonly ComboBox _presetPicker;
    private readonly TextBox _presetKey;
    private readonly Button _addPreset;
    private readonly ListView _providers;
    private readonly Button _test;
    private readonly Button _refresh;
    private readonly Button _remove;
    private readonly Dictionary<string, ListBox> _chains = new();
    private readonly ComboBox _modelPicker;
    private readonly ComboBox _slotPicker;
    private readonly Button _addToSlot;
    private readonly Button _up;
    private readonly Button _down;
    private readonly Button _drop;
    private readonly Button _saveSlots;
    private IReadOnlyList<ProviderInfo> _providerData = [];
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _reloadLock = new(1, 1);
    private bool _busy;
    private bool _dirty;
    private int _row;

    public ModelsWindow(RouterController router)
    {
        _router = router;
        DialogChrome.Apply(this, "OmnisRouter models");

        _grid = DialogChrome.Grid(
            new ColumnStyle(SizeType.AutoSize),
            new ColumnStyle(SizeType.Absolute, 230f),
            new ColumnStyle(SizeType.Percent, 100f),
            new ColumnStyle(SizeType.AutoSize));

        AddFull(new Label
        {
            Text = "Send each Claude model to a model of your choosing. Add a provider, then give each slot an ordered list: "
                 + "if the first is rate-limited or down, the next one answers. An empty slot goes to the router's scorer.",
            AutoSize = true,
            MaximumSize = new Size(DialogWidth - 28, 0),
            Margin = new Padding(0, 0, 0, 8),
        });

        _notReady = new Label { Text = "Start the router first. Everything here is disabled until it is ready.", AutoSize = true, ForeColor = Color.Firebrick };
        AddFull(_notReady);

        AddFull(DialogChrome.Title("Providers"));
        _presetPicker = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 0, 8, 0) };
        _presetKey = new TextBox { UseSystemPasswordChar = true, PlaceholderText = "API key (not needed for local)", Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 0, 8, 0) };
        _addPreset = new Button { Text = "Add", AutoSize = true, MinimumSize = new Size(72, 26) };
        AddRow(new Label { Text = "Add", AutoSize = true, Anchor = AnchorStyles.Left }, _presetPicker, _presetKey, _addPreset);

        _providers = new ListView { View = View.Details, FullRowSelect = true, MultiSelect = false, HeaderStyle = ColumnHeaderStyle.Nonclickable, Height = 140, Dock = DockStyle.Fill };
        _providers.Columns.Add("Provider", 200);
        _providers.Columns.Add("Status", 130);
        _providers.Columns.Add("Models", 80);
        AddFull(_providers);

        _test = new Button { Text = "Test", AutoSize = true, MinimumSize = new Size(72, 26) };
        _refresh = new Button { Text = "Refresh models", AutoSize = true, MinimumSize = new Size(110, 26) };
        _remove = new Button { Text = "Remove", AutoSize = true, MinimumSize = new Size(80, 26) };
        var providerButtons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 4, 0, 10) };
        providerButtons.Controls.AddRange([_test, _refresh, _remove]);
        AddFull(providerButtons);

        AddFull(DialogChrome.Title("Slots"));
        foreach (var slot in Slots)
        {
            var list = new ListBox { Height = 52, IntegralHeight = false, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 0, 0, 6) };
            _chains[slot] = list;
            list.SelectedIndexChanged += (_, _) =>
            {
                if (list.SelectedIndex >= 0)
                {
                    foreach (var other in _chains.Values.Where(o => o != list))
                    {
                        other.ClearSelected();
                    }
                }
            };
            var name = new Label { Text = char.ToUpperInvariant(slot[0]) + slot[1..], AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Top, Margin = new Padding(0, 4, 12, 0) };
            _grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _grid.Controls.Add(name, 0, _row);
            _grid.Controls.Add(list, 1, _row);
            _grid.SetColumnSpan(list, 3);
            _row++;
        }

        _slotPicker = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 90, Margin = new Padding(0, 0, 8, 0) };
        _slotPicker.Items.AddRange(Slots);
        _slotPicker.SelectedIndex = 3;
        _modelPicker = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 0, 8, 0) };
        _addToSlot = new Button { Text = "Add to slot", AutoSize = true, MinimumSize = new Size(90, 26) };
        _grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _grid.Controls.Add(_slotPicker, 0, _row);
        _grid.Controls.Add(_modelPicker, 1, _row);
        _grid.SetColumnSpan(_modelPicker, 2);
        _grid.Controls.Add(_addToSlot, 3, _row);
        _row++;

        _up = new Button { Text = "Up", AutoSize = true, MinimumSize = new Size(60, 26) };
        _down = new Button { Text = "Down", AutoSize = true, MinimumSize = new Size(60, 26) };
        _drop = new Button { Text = "Take out", AutoSize = true, MinimumSize = new Size(80, 26) };
        var slotButtons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 4, 0, 0) };
        slotButtons.Controls.AddRange([_up, _down, _drop]);
        AddFull(slotButtons);

        _error = new Label { AutoSize = true, ForeColor = Color.Firebrick, MaximumSize = new Size(DialogWidth - 28, 0), Margin = new Padding(0, 6, 0, 0) };
        AddFull(_error);

        _saveSlots = DialogChrome.Button("Save slots");
        var close = DialogChrome.Button("Close", DialogResult.OK);
        DialogChrome.Compose(this, DialogWidth, _grid, DialogChrome.ButtonBar(close, _saveSlots));
        CancelButton = close;

        _addPreset.Click += async (_, _) => await RunAsync(AddPresetAsync);
        _test.Click += async (_, _) => await RunAsync(TestAsync);
        _refresh.Click += async (_, _) => await RunAsync(RefreshModelsAsync);
        _remove.Click += async (_, _) => await RunAsync(RemoveAsync);
        _addToSlot.Click += (_, _) => AddToSlot();
        _up.Click += (_, _) => MoveSelected(-1);
        _down.Click += (_, _) => MoveSelected(+1);
        _drop.Click += (_, _) => Drop();
        _saveSlots.Click += async (_, _) => await RunAsync(SaveSlotsAsync);

        _router.StatusChanged += OnStatusChanged;
        FormClosed += (_, _) =>
        {
            _router.StatusChanged -= OnStatusChanged;
            _cts.Cancel();
        };
        Load += async (_, _) => await ReloadAsync(force: true);
        ApplyGate();
    }

    private bool IsReady => _router.ManagementClient is not null && _router.Status.State == RouterProcessState.Running;

    private RouterManagementClient Client => _router.ManagementClient ?? throw new HttpRequestException("The router is not running.");

    private CancellationToken Ct => _cts.Token;

    private bool Gone => IsDisposed || Ct.IsCancellationRequested;

    private void OnStatusChanged(object? sender, RouterStatus status)
    {
        if (Gone)
        {
            return;
        }

        ApplyGate();
        if (status.State == RouterProcessState.Running)
        {
            _ = ReloadAsync(force: false);
        }
    }

    private void ApplyGate()
    {
        var ready = IsReady;
        _notReady.Visible = !ready;
        foreach (var c in new Control[] { _presetPicker, _presetKey, _providers, _slotPicker, _modelPicker, _addToSlot, _up, _down, _drop })
        {
            c.Enabled = ready;
        }

        // These start a call, so they also stay off for as long as one is in flight.
        foreach (var c in new Control[] { _addPreset, _test, _refresh, _remove, _saveSlots })
        {
            c.Enabled = ready && !_busy;
        }

        foreach (var list in _chains.Values)
        {
            list.Enabled = ready;
        }
    }

    private void Show(string text, Color colour)
    {
        _error.ForeColor = colour;
        _error.Text = text;
    }

    private void ShowError(string text) => Show(text, Color.Firebrick);

    private void ShowOk(string text) => Show(text, Color.SeaGreen);

    private void ShowInfo(string text) => Show(text, Color.DimGray);

    /// <summary>
    /// Runs one user action: one at a time, buttons off for its length and back on in finally. A router
    /// error, a timeout, or the form closing under it ends up in the message line, never on the UI thread.
    /// </summary>
    private async Task RunAsync(Func<Task> action)
    {
        if (_busy || Gone)
        {
            return;
        }

        _busy = true;
        ApplyGate();
        ShowInfo("");
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ObjectDisposedException)
        {
            if (!Gone)
            {
                ShowError(Describe(ex));
            }
        }
        finally
        {
            _busy = false;
            if (!Gone)
            {
                ApplyGate();
            }
        }
    }

    /// <summary>
    /// Refills the pickers and lists from the router. Reloads queue behind each other rather than
    /// overlapping. Unsaved slot edits survive a reload unless <paramref name="force"/> is set.
    /// Returns false (with the reason on screen) when the reload failed.
    /// </summary>
    private async Task<bool> ReloadAsync(bool force)
    {
        if (!IsReady || Gone)
        {
            return false;
        }

        try
        {
            await _reloadLock.WaitAsync(Ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        try
        {
            var client = Client;
            var presets = await client.ListPresetsAsync(Ct).ConfigureAwait(true);
            var providers = await client.ListProvidersAsync(Ct).ConfigureAwait(true);
            var slots = await client.GetSlotsAsync(Ct).ConfigureAwait(true);
            if (Gone)
            {
                return false;
            }

            _providerData = providers;
            var added = providers.Select(p => p.Id).ToHashSet();
            _presetPicker.Items.Clear();
            foreach (var preset in presets.Where(p => !added.Contains(p.Id)))
            {
                _presetPicker.Items.Add(new PickerItem(preset.Id, preset.DisplayName));
            }

            if (_presetPicker.Items.Count > 0)
            {
                _presetPicker.SelectedIndex = 0;
            }

            var selected = SelectedProvider;
            _providers.Items.Clear();
            foreach (var p in providers)
            {
                var status = p.IsLocal ? "local" : p.HasKey ? "key set" : "no key";
                _providers.Items.Add(new ListViewItem([p.DisplayName, status, p.Models.Count.ToString()]) { Tag = p.Id, Selected = p.Id == selected });
            }

            _modelPicker.Items.Clear();
            foreach (var p in providers.Where(p => p.IsLocal || p.HasKey))
            {
                foreach (var m in p.Models)
                {
                    _modelPicker.Items.Add(new PickerItem($"{p.Id}/{m.Id}", $"{p.Id}/{m.Id}   ({m.PriceTag(p.IsLocal)})"));
                }
            }

            if (force || !_dirty)
            {
                foreach (var slot in Slots)
                {
                    _chains[slot].Items.Clear();
                    foreach (var item in slots.TryGetValue(slot, out var chain) ? chain : [])
                    {
                        _chains[slot].Items.Add(item);
                    }
                }

                _dirty = false;
            }

            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ObjectDisposedException)
        {
            if (!Gone)
            {
                ShowError(Describe(ex));
            }

            return false;
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    private async Task AddPresetAsync()
    {
        if (_presetPicker.SelectedItem is not PickerItem preset)
        {
            return;
        }

        var key = _presetKey.Text.Trim();
        await Client.AddProviderFromPresetAsync(preset.Value, key.Length == 0 ? null : key, Ct).ConfigureAwait(true);
        if (Gone)
        {
            return;
        }

        _presetKey.Clear();
        await ReloadAsync(force: false).ConfigureAwait(true);
    }

    private string? SelectedProvider => _providers.SelectedItems.Count == 1 ? _providers.SelectedItems[0].Tag as string : null;

    private async Task TestAsync()
    {
        if (SelectedProvider is not { } id)
        {
            ShowError("Pick a provider first.");
            return;
        }

        ShowInfo($"Testing {id}...");
        var result = await Client.TestProviderAsync(id, model: null, Ct).ConfigureAwait(true);
        if (Gone)
        {
            return;
        }

        if (result.Ok)
        {
            ShowOk($"{id}/{result.Model} answered in {result.LatencyMs} ms.");
        }
        else
        {
            ShowError($"{id}/{result.Model} failed: {result.Error}");
        }
    }

    private async Task RefreshModelsAsync()
    {
        if (SelectedProvider is not { } id || _providerData.FirstOrDefault(p => p.Id == id) is not { BuiltIn: false })
        {
            ShowError("Pick a provider you've added. Built-in model lists come with the router.");
            return;
        }

        await Client.RefreshModelsAsync(id, Ct).ConfigureAwait(true);
        if (!Gone)
        {
            await ReloadAsync(force: false).ConfigureAwait(true);
        }
    }

    private async Task RemoveAsync()
    {
        if (SelectedProvider is not { } id || _providerData.FirstOrDefault(p => p.Id == id) is not { BuiltIn: false })
        {
            ShowError("Pick a provider you've added. Built-ins can't be removed, only their keys.");
            return;
        }

        var removed = await Client.RemoveProviderAsync(id, Ct).ConfigureAwait(true);
        if (Gone)
        {
            return;
        }

        // The router has dropped the provider, so unsaved slot edits that name it are stale: reload for real.
        var reloaded = await ReloadAsync(force: true).ConfigureAwait(true);
        if (reloaded && !Gone)
        {
            ShowInfo(removed > 0
                ? $"Removed {id}, and took it out of {removed} slot entr{(removed == 1 ? "y" : "ies")}."
                : $"Removed {id}.");
        }
    }

    private void AddToSlot()
    {
        if (_slotPicker.SelectedItem is not string slot || _modelPicker.SelectedItem is not PickerItem model)
        {
            return;
        }

        var list = _chains[slot];
        if (list.Items.Contains(model.Value) || list.Items.Count >= 5)
        {
            ShowError(list.Items.Count >= 5 ? "A slot holds at most five models." : "That model is already in the slot.");
            return;
        }

        ShowInfo("");
        list.Items.Add(model.Value);
        _dirty = true;
    }

    private (ListBox List, int Index)? Selected()
    {
        var list = _chains.Values.FirstOrDefault(l => l.SelectedIndex >= 0);
        return list is null ? null : (list, list.SelectedIndex);
    }

    private void MoveSelected(int delta)
    {
        if (Selected() is not { } s)
        {
            return;
        }

        var target = s.Index + delta;
        if (target < 0 || target >= s.List.Items.Count)
        {
            return;
        }

        var item = s.List.Items[s.Index];
        s.List.Items.RemoveAt(s.Index);
        s.List.Items.Insert(target, item);
        s.List.SelectedIndex = target;
        _dirty = true;
    }

    private void Drop()
    {
        if (Selected() is { } s)
        {
            s.List.Items.RemoveAt(s.Index);
            _dirty = true;
        }
    }

    private async Task SaveSlotsAsync()
    {
        var slots = Slots.ToDictionary(s => s, s => (IReadOnlyList<string>)_chains[s].Items.Cast<string>().ToList());
        await Client.PutSlotsAsync(slots, Ct).ConfigureAwait(true);
        if (Gone)
        {
            return;
        }

        _dirty = false;
        ShowOk("Slots saved. New requests use them straight away.");
    }
    private static string Describe(Exception ex) =>
        ex switch
        {
            RouterApiException api => $"{api.Code}: {api.ServerMessage}",
            TaskCanceledException => "The router took too long to answer.",
            _ => "Couldn't reach the router.",
        };

    private void AddRow(Control c0, Control c1, Control c2, Control c3)
    {
        _grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _grid.Controls.Add(c0, 0, _row);
        _grid.Controls.Add(c1, 1, _row);
        _grid.Controls.Add(c2, 2, _row);
        _grid.Controls.Add(c3, 3, _row);
        _row++;
    }

    private void AddFull(Control control)
    {
        _grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _grid.Controls.Add(control, 0, _row);
        _grid.SetColumnSpan(control, 4);
        _row++;
    }

    private sealed record PickerItem(string Value, string Display)
    {
        public override string ToString() => Display;
    }
}
