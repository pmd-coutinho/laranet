using Xunit;
using System.Buffers.Binary;
using System.Text;
using LaraNet.Core.Encryption;
using LaraNet.Core.Pagination;

namespace LaraNet.Tests.Encryption;

/// <summary>
/// M24: the PHP <c>serialize</c> subset <c>Crypt::encrypt</c> uses: scalars, strings and arrays only, written and read
/// as PHP 8.4 does (recorded), and everything else refused: objects, references, custom serialization and enums never
/// reach a constructor, so a payload cannot instantiate a type.
/// </summary>
public sealed class PhpSerializeM24Tests
{
    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    [Fact]
    public void Floats_are_written_as_php_writes_them()
    {
        foreach (var item in M24Recording.Section("serialize")["floats"]!.AsArray())
        {
            var bits = Convert.FromHexString(item!["bits"]!.GetValue<string>());
            var value = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(bits));
            var expected = item["serialized"]!.GetValue<string>();
            Assert.Equal(expected, Text(PhpSerializer.Serialize(value)));
            // And read back to the same bits (NaN to a NaN).
            var read = (double)PhpSerializer.Unserialize(Encoding.ASCII.GetBytes(expected))!;
            if (double.IsNaN(value))
                Assert.True(double.IsNaN(read));
            else
                Assert.Equal(BitConverter.DoubleToInt64Bits(value), BitConverter.DoubleToInt64Bits(read));
        }
    }

    [Fact]
    public void Php_values_round_trip_byte_for_byte()
    {
        foreach (var item in M24Recording.Section("serialize")["roundtrip"]!.AsArray())
        {
            var bytes = Convert.FromBase64String(item!.GetValue<string>());
            Assert.Equal(Text(bytes), Text(PhpSerializer.Serialize(PhpSerializer.Unserialize(bytes))));
        }
    }

    [Fact]
    public void Objects_references_and_custom_serialization_are_refused()
    {
        foreach (var item in M24Recording.Section("serialize")["refused"]!.AsArray())
        {
            var bytes = Convert.FromBase64String(item!["serialized"]!.GetValue<string>());
            // PHP would build an object (or a reference) from most of these; LaraNet reads none of them.
            Assert.ThrowsAny<Exception>(() => PhpSerializer.Unserialize(bytes));
        }
        Assert.Throws<NotSupportedException>(() => PhpSerializer.Unserialize("O:8:\"stdClass\":0:{}"u8));
        Assert.Throws<NotSupportedException>(() => PhpSerializer.Unserialize("a:1:{i:0;O:8:\"DateTime\":0:{}}"u8));
        Assert.Throws<NotSupportedException>(() => PhpSerializer.Unserialize("C:11:\"ArrayObject\":0:{}"u8));
    }

    [Fact]
    public void Malformed_input_is_refused_where_php_refuses_it()
    {
        foreach (var item in M24Recording.Section("serialize")["malformed"]!.AsArray())
        {
            var bytes = Convert.FromBase64String(item!["serialized"]!.GetValue<string>());
            var phpReads = item["php_reads_it"]!.GetValue<bool>();
            // PHP reads "i:1;junk" (it ignores what follows the value); LaraNet is stricter and refuses trailing data.
            Assert.ThrowsAny<Exception>(() => PhpSerializer.Unserialize(bytes));
            _ = phpReads;
        }
    }

    [Fact]
    public void Nesting_is_limited()
    {
        var deep = new StringBuilder();
        for (var i = 0; i < PhpSerializer.MaxDepth + 1; i++)
            deep.Append("a:1:{i:0;");
        deep.Append("N;");
        deep.Append('}', PhpSerializer.MaxDepth + 1);
        Assert.Throws<FormatException>(() => PhpSerializer.Unserialize(Encoding.ASCII.GetBytes(deep.ToString())));
    }

    [Fact]
    public void Lengths_are_checked_against_the_input()
    {
        // A declared string or array length larger than the input never allocates that much.
        Assert.Throws<FormatException>(() => PhpSerializer.Unserialize("s:2147483647:\"x\";"u8));
        Assert.Throws<FormatException>(() => PhpSerializer.Unserialize("a:2147483647:{}"u8));
    }

    [Fact]
    public void Dotnet_values_map_to_php_types()
    {
        var array = new PhpArray();
        array.Set("name", "Ünï");
        array.Set(5L, true);
        Assert.Equal("a:2:{s:4:\"name\";s:5:\"Ünï\";i:5;b:1;}", Text(PhpSerializer.Serialize(array)));
        Assert.Equal("a:2:{i:0;i:1;i:1;d:2.5;}", Text(PhpSerializer.Serialize(new object[] { 1, 2.5 })));
        Assert.Equal("N;", Text(PhpSerializer.Serialize(null)));
        Assert.Throws<ArgumentException>(() => PhpSerializer.Serialize(new Uri("https://example.com")));
        var read = Assert.IsType<PhpArray>(PhpSerializer.Unserialize("a:2:{s:1:\"a\";i:1;i:7;s:1:\"b\";}"u8));
        Assert.Equal(1L, read["a"]);
        Assert.Equal("b", read[7L]);
    }
}
