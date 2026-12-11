using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Store;

namespace OmnisRouter.Api.Tests;

public class ProviderIdMigrationTests
{
    private sealed class PassThroughCipher : ISecretCipher
    {
        public byte[] Encrypt(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData = default) => plaintext.ToArray();
        public byte[] Decrypt(ReadOnlySpan<byte> blob, ReadOnlySpan<byte> associatedData = default) => blob.ToArray();
    }

    [Fact]
    public void Integer_providers_become_slugs()
    {
        var path = Path.Combine(Path.GetTempPath(), $"omnis-provid-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<OmnisRouterDbContext>()
                .UseSqlite($"Data Source={path}", s => s.MigrationsAssembly("OmnisRouter.Store.Migrations.Sqlite"))
                .Options;

            using (var db = new OmnisRouterDbContext(options, new PassThroughCipher()))
            {
                db.GetService<IMigrator>().Migrate("20260918221846_CacheWaste");
                db.Database.ExecuteSqlRaw(
                    "INSERT INTO ProviderKeys (Id, TenantId, Provider, Label, ApiKeyEncrypted, KeyVersion, CreatedAt) " +
                    "VALUES ('k0','default',0,'a',x'00',1,'2026-01-01'), ('k1','default',1,'o',x'00',1,'2026-01-01'), " +
                    "('k2','default',2,'g',x'00',1,'2026-01-01'), ('k3','default',3,'r',x'00',1,'2026-01-01')");
                db.Database.ExecuteSqlRaw(
                    "INSERT INTO Usages (Id, TenantId, Date, Provider, ModelId, Requests, InputTokens, OutputTokens, CostUsd, CostVsBigUsd) " +
                    "VALUES ('u1','default','2026-01-01',2,'gemini-x',1,1,1,'0','0')");
                db.Database.Migrate();
            }

            using var conn = new SqliteConnection($"Data Source={path}");
            conn.Open();
            Assert.Equal(["anthropic", "gemini", "openai", "openrouter"], ReadColumn(conn, "SELECT Provider FROM ProviderKeys ORDER BY Provider"));
            Assert.Equal(["gemini"], ReadColumn(conn, "SELECT Provider FROM Usages"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static List<string> ReadColumn(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }
}
