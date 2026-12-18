using System.Diagnostics;
using System.Text;
using LaraNet.Core.Encryption;
using LaraNet.Core.Pagination;
using LaraNet.Data.Encryption;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LaraNet.Tests.Encryption;

// Its own context type: EF caches a model per context type, with the converters (and so the encrypter) it was built
// with, so a second key on M24SecretsContext would break EncryptedConverterM24Tests.
internal sealed class M24GuardedContext(DbContextOptions<M24GuardedContext> options, Encrypter encrypter) : DbContext(options)
{
    public DbSet<M24SecretRow> Rows => Set<M24SecretRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var row = modelBuilder.Entity<M24SecretRow>();
        row.ToTable("guarded_secrets");
        row.Property(r => r.Secret).IsEncrypted(encrypter);
        row.Property(r => r.Note!).IsEncrypted(encrypter);
        row.Property(r => r.Options).IsEncryptedJson(encrypter, M24OptionsJson.Default.M24Options);
    }
}

/// <summary>
/// M24 review fixes for data: <c>unserialize</c> of many keys is linear and capped; a query that filters, sorts or groups
/// on an encrypted column throws when it is compiled instead of quietly matching nothing.
/// </summary>
public sealed class ReviewFixesM24DataTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    // One key for every instance: the model cached for M24GuardedContext keeps the encrypter it was built with.
    private static readonly Encrypter s_encrypter = Encrypter.FromAppKey("base64:" + Convert.ToBase64String(new byte[32]), null, "aes-256-cbc");

    public ReviewFixesM24DataTests()
    {
        _connection.Open();
        using var context = Context();
        context.Database.EnsureCreated();
        context.Rows.Add(new M24SecretRow { Secret = "alpha", Note = "n" });
        context.Rows.Add(new M24SecretRow { Secret = "beta" });
        context.SaveChanges();
    }

    public void Dispose() => _connection.Dispose();

    private M24GuardedContext Context(bool guard = true)
    {
        var options = new DbContextOptionsBuilder<M24GuardedContext>().UseSqlite(_connection);
        if (guard)
            options.AddEncryptedColumnGuard();
        return new M24GuardedContext(options.Options, s_encrypter);
    }

    [Fact]
    public void Unserializing_many_keys_is_linear()
    {
        const int count = 100_000;
        var text = new StringBuilder($"a:{count}:{{");
        for (var i = 0; i < count; i++)
            text.Append("s:").Append(("k" + i).Length).Append(":\"k").Append(i).Append("\";i:").Append(i).Append(';');
        text.Append('}');
        var bytes = Encoding.UTF8.GetBytes(text.ToString());
        var watch = Stopwatch.StartNew();
        var array = (PhpArray)PhpSerializer.Unserialize(bytes)!;
        watch.Stop();
        Assert.Equal(count, array.Count);
        Assert.Equal(99_999L, array["k99999"]);
        // Quadratic lookups took minutes here; indexed, well under a second.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"took {watch.Elapsed}");
    }

    [Fact]
    public void A_php_array_stays_correct_past_the_index_threshold()
    {
        var array = new PhpArray();
        for (var i = 0; i < 40; i++)
            array.Set("k" + i, i);
        array.Set("k5", "again");
        Assert.Equal(40, array.Count);
        Assert.Equal("again", array["k5"]);
        Assert.True(array.Remove("k6"));
        Assert.False(array.ContainsKey("k6"));
        Assert.Equal(39, array.Count);
        Assert.Equal(39, array["k39"]);
        array.Set("k6", 6);
        Assert.Equal(6, array["k6"]);
        // Integer-like string keys are integers, as in PHP.
        array.Set("7", "seven");
        Assert.Equal("seven", array[7L]);
    }

    [Fact]
    public void Unserialize_caps_the_entries_and_the_input()
    {
        // Refused when the count is read, before any entry is: the declared count is over the cap.
        var huge = Encoding.ASCII.GetBytes($"a:{PhpSerializer.MaxEntries + 1}:{{}}");
        Assert.Contains("more than 1000000 array entries", Assert.Throws<FormatException>(() => PhpSerializer.Unserialize(huge)).Message, StringComparison.Ordinal);
        // Nested arrays count together.
        var nested = Encoding.ASCII.GetBytes($"a:1:{{i:0;a:{PhpSerializer.MaxEntries}:{{}}}}");
        Assert.Contains("array entries", Assert.Throws<FormatException>(() => PhpSerializer.Unserialize(nested)).Message, StringComparison.Ordinal);
        // Input over 16 MiB is refused before it is parsed.
        var long_ = new byte[PhpSerializer.MaxInputBytes + 1];
        Assert.Contains("longer than", Assert.Throws<FormatException>(() => PhpSerializer.Unserialize(long_)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Filtering_sorting_or_grouping_on_an_encrypted_column_throws()
    {
        using var context = Context();
        var where = Assert.Throws<InvalidOperationException>(() => context.Rows.Where(r => r.Secret == "alpha").ToList());
        Assert.Contains("M24SecretRow.Secret", where.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => context.Rows.Where(r => r.Secret.Contains("al")).ToList());
        Assert.Throws<InvalidOperationException>(() => context.Rows.OrderBy(r => r.Secret).ToList());
        Assert.Throws<InvalidOperationException>(() => context.Rows.OrderBy(r => r.Id).ThenBy(r => r.Note).ToList());
        Assert.Throws<InvalidOperationException>(() => context.Rows.GroupBy(r => r.Secret).Select(g => g.Key).ToList());
        Assert.Throws<InvalidOperationException>(() => context.Rows.Any(r => r.Secret == "alpha"));
        Assert.Throws<InvalidOperationException>(() => context.Rows.FirstOrDefault(r => r.Secret == "alpha"));
        Assert.Throws<InvalidOperationException>(() => context.Rows.Where(r => EF.Property<string>(r, "Secret") == "alpha").ToList());
    }

    [Fact]
    public void Reading_and_null_checks_on_an_encrypted_column_still_work()
    {
        using var context = Context();
        Assert.Equal(["alpha", "beta"], context.Rows.OrderBy(r => r.Id).Select(r => r.Secret).ToList());
        Assert.Equal("alpha", context.Rows.Single(r => r.Note != null).Secret);
        Assert.Equal("beta", context.Rows.Single(r => r.Note == null).Secret);
        Assert.Equal(2, context.Rows.Count());
        Assert.Equal("beta", context.Rows.Where(r => r.Id == 2).Select(r => r.Secret).Single());
    }

    public sealed class M24SecretDto
    {
        public int Id { get; set; }

        public string Value { get; set; } = "";
    }

    [Fact]
    public void Operators_on_a_projected_encrypted_value_throw()
    {
        // Recheck R1: without a lambda on the entity, these compared, sorted or de-duplicated ciphertext.
        using var context = Context();
        var secrets = context.Rows.Select(r => r.Secret);
        var notes = context.Rows.Select(r => r.Note!);
        var cases = new (string Name, Action Query)[]
        {
            ("Contains", () => secrets.Contains("alpha")),
            ("Distinct", () => secrets.Distinct().Count()),
            ("Max", () => secrets.Max()),
            ("Min", () => secrets.Min()),
            ("OrderBy", () => secrets.OrderBy(x => x).ToList()),
            ("OrderByDescending", () => secrets.Take(5).OrderByDescending(x => x).ToList()),
            ("GroupBy", () => secrets.GroupBy(x => x).Select(g => g.Key).ToList()),
            ("Where", () => secrets.Where(x => x.StartsWith("al")).ToList()),
            ("Union", () => secrets.Union(notes).ToList()),
            ("Intersect", () => secrets.Intersect(notes).ToList()),
            ("Except", () => context.Rows.Select(r => r.Id.ToString()).Except(secrets).ToList()),
            ("Count", () => context.Rows.Select(r => new { r.Secret }).Count(x => x.Secret == "alpha")),
            ("Distinct", () => context.Rows.Select(r => new { r.Id, r.Secret }).Distinct().Count()),
            ("OrderBy", () => context.Rows.Select(r => new { r.Id, r.Secret }).OrderBy(x => x.Secret).ToList()),
            ("Where", () => context.Rows.Select(r => new M24SecretDto { Id = r.Id, Value = r.Secret }).Where(d => d.Value == "alpha").ToList()),
            ("Contains", () => context.Rows.Select(r => new { r.Secret }).Select(x => x.Secret).Contains("alpha")),
        };
        var missed = new List<string>();
        for (var i = 0; i < cases.Length; i++)
        {
            var (name, query) = cases[i];
            try
            {
                query();
                missed.Add($"{i}:{name} ran");
            }
            catch (InvalidOperationException error) when (error.Message.Contains("M24SecretRow.", StringComparison.Ordinal)
                                                         && error.Message.Contains(" in " + name + ".", StringComparison.Ordinal))
            {
            }
        }
        Assert.True(missed.Count == 0, "Not refused: " + string.Join(", ", missed));
    }

    [Fact]
    public void Reading_a_projected_encrypted_value_still_works()
    {
        using var context = Context();
        Assert.Equal(["alpha", "beta"], context.Rows.OrderBy(r => r.Id).Select(r => r.Secret).ToList());
        Assert.Equal(["alpha"], context.Rows.OrderBy(r => r.Id).Select(r => r.Secret).Take(1).ToList());
        Assert.Equal(2, context.Rows.Select(r => r.Secret).Count());
        Assert.Equal(1, context.Rows.Select(r => r.Note).Count(x => x != null));
        Assert.Equal(2, context.Rows.Select(r => r.Id).Max());
        Assert.Equal("alpha", context.Rows.Select(r => new { r.Id, r.Secret }).Where(x => x.Id == 1).Select(x => x.Secret).Single());
        Assert.Equal(["alpha", "beta"], context.Rows.Select(r => new { r.Id, r.Secret }).OrderBy(x => x.Id).Select(x => x.Secret).ToList());
        Assert.Equal("beta", context.Rows.Select(r => new M24SecretDto { Id = r.Id, Value = r.Secret }).Single(d => d.Id == 2).Value);
        // Concat appends (UNION ALL) and compares nothing, so it reads correctly.
        Assert.Equal(["alpha", "beta", "n"], context.Rows.Select(r => r.Secret).Concat(context.Rows.Where(r => r.Note != null).Select(r => r.Note!)).AsEnumerable().Order().ToList());
    }

    [Fact]
    public void Without_the_guard_the_query_quietly_matches_nothing()
    {
        // Why the guard exists: each payload has a random IV, so the parameter never equals the stored value.
        using var context = Context(guard: false);
        Assert.Empty(context.Rows.Where(r => r.Secret == "alpha").ToList());
    }
}
