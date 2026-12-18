using System.Text.Json.Serialization;
using LaraNet.Core.Encryption;
using LaraNet.Data.Encryption;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LaraNet.Tests.Encryption;

public sealed class M24SecretRow
{
    public int Id { get; set; }

    public string Secret { get; set; } = "";

    public string? Note { get; set; }

    public M24Options Options { get; set; } = new();
}

public sealed class M24Options
{
    public bool Dark { get; set; }

    public List<string> Tags { get; set; } = [];
}

[JsonSerializable(typeof(M24Options))]
internal sealed partial class M24OptionsJson : JsonSerializerContext;

internal sealed class M24SecretsContext(DbContextOptions<M24SecretsContext> options, Encrypter encrypter) : DbContext(options)
{
    public DbSet<M24SecretRow> Rows => Set<M24SecretRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var row = modelBuilder.Entity<M24SecretRow>();
        row.ToTable("secrets");
        row.Property(r => r.Secret).IsEncrypted(encrypter);
        row.Property(r => r.Note!).IsEncrypted(encrypter);
        row.Property(r => r.Options).IsEncryptedJson(encrypter, M24OptionsJson.Default.M24Options);
    }
}

/// <summary>
/// M24: Laravel's <c>encrypted</c> and <c>encrypted:array</c> casts as EF Core value converters: the column holds
/// <c>Crypt::encryptString</c> of the value (or of its JSON), so rows Laravel wrote read here and the other way round.
/// </summary>
public sealed class EncryptedConverterM24Tests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly Encrypter _encrypter;

    public EncryptedConverterM24Tests()
    {
        _connection.Open();
        // The aes-256-cbc key Laravel used in the recording, so recorded payloads read as rows.
        var entry = M24Recording.Section("crypt")["ciphers"]!["aes-256-cbc"]!;
        _encrypter = Encrypter.FromAppKey(entry["key"]!.GetValue<string>(), [entry["previous"]!.GetValue<string>()], "aes-256-cbc");
        using var context = Context();
        context.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    private M24SecretsContext Context()
        => new(new DbContextOptionsBuilder<M24SecretsContext>().UseSqlite(_connection).Options, _encrypter);

    private string Column(string name, int id)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"SELECT \"{name}\" FROM secrets WHERE Id = {id}";
        return (string)command.ExecuteScalar()!;
    }

    [Fact]
    public void Encrypted_string_round_trips_through_ef()
    {
        using (var context = Context())
        {
            context.Rows.Add(new M24SecretRow { Id = 1, Secret = "s3cret", Note = null });
            context.SaveChanges();
        }
        var stored = Column("Secret", 1);
        Assert.True(Encrypter.AppearsEncrypted(stored));
        Assert.DoesNotContain("s3cret", stored, StringComparison.Ordinal);
        Assert.Equal("s3cret", _encrypter.DecryptString(stored));
        using (var context = Context())
        {
            var row = context.Rows.Single();
            Assert.Equal("s3cret", row.Secret);
            Assert.Null(row.Note);
        }
    }

    [Fact]
    public void Rows_laravel_wrote_are_read()
    {
        // encryptString payloads from the recording, one per key: the current one and a previous one.
        var entry = M24Recording.Section("crypt")["ciphers"]!["aes-256-cbc"]!;
        var current = entry["strings"]!.AsArray().Last(i => Convert.FromBase64String(i!["plaintext"]!.GetValue<string>()).Length > 0)!;
        var previous = entry["previous_payloads"]!.AsArray().Last(i => Convert.FromBase64String(i!["plaintext"]!.GetValue<string>()).Length > 0)!;
        using (var command = _connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO secrets (Id, Secret, Note, Options) VALUES (2, $s, $n, $o)";
            command.Parameters.AddWithValue("$s", current["payload"]!.GetValue<string>());
            command.Parameters.AddWithValue("$n", previous["payload"]!.GetValue<string>());
            command.Parameters.AddWithValue("$o", _encrypter.EncryptString("{\"Dark\":true,\"Tags\":[\"x\"]}"));
            command.ExecuteNonQuery();
        }
        using var context = Context();
        var row = context.Rows.Single(r => r.Id == 2);
        Assert.Equal(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(current["plaintext"]!.GetValue<string>())), row.Secret);
        Assert.Equal(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(previous["plaintext"]!.GetValue<string>())), row.Note);
        Assert.True(row.Options.Dark);
    }

    [Fact]
    public void Encrypted_json_round_trips_through_ef()
    {
        using (var context = Context())
        {
            context.Rows.Add(new M24SecretRow { Id = 3, Secret = "x", Options = new M24Options { Dark = true, Tags = ["a"] } });
            context.SaveChanges();
        }
        Assert.Equal("{\"Dark\":true,\"Tags\":[\"a\"]}", _encrypter.DecryptString(Column("Options", 3)));
        using (var context = Context())
        {
            // A change inside the value is tracked (the comparer compares JSON).
            var row = context.Rows.Single(r => r.Id == 3);
            row.Options.Tags.Add("b");
            context.SaveChanges();
        }
        Assert.Equal("{\"Dark\":true,\"Tags\":[\"a\",\"b\"]}", _encrypter.DecryptString(Column("Options", 3)));
    }

    [Fact]
    public void A_tampered_column_does_not_read()
    {
        using (var context = Context())
        {
            context.Rows.Add(new M24SecretRow { Id = 4, Secret = "x" });
            context.SaveChanges();
        }
        using (var command = _connection.CreateCommand())
        {
            command.CommandText = "UPDATE secrets SET Secret = $s WHERE Id = 4";
            command.Parameters.AddWithValue("$s", new Encrypter(Encrypter.GenerateKey("aes-256-cbc"), "aes-256-cbc").EncryptString("forged"));
            command.ExecuteNonQuery();
        }
        using var context2 = Context();
        Assert.Throws<DecryptException>(() => context2.Rows.Single(r => r.Id == 4));
    }
}
