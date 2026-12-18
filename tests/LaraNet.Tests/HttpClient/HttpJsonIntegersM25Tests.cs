using LaraNet.Core.Http.Client;
using LaraNet.Core.Pagination;
using Xunit;

namespace LaraNet.Tests.Outbound;

/// <summary>
/// M25 follow-up to M24: the HTTP client's PHP view of a JSON body keeps PHP's int and float apart, as
/// <c>json_decode</c> does. A conditional that mixed <c>long</c> and <c>double</c> turned every integer into a double.
/// </summary>
public sealed class HttpJsonIntegersM25Tests
{
    [Fact]
    public void JsonIntegersStayIntegersAndFractionsStayFloats()
    {
        Assert.IsType<long>(ClientRequest.JsonToPhp("5"u8));
        Assert.Equal(5L, ClientRequest.JsonToPhp("5"u8));
        Assert.IsType<long>(ClientRequest.JsonToPhp("-9007199254740993"u8));
        Assert.IsType<double>(ClientRequest.JsonToPhp("5.5"u8));
        Assert.IsType<double>(ClientRequest.JsonToPhp("1e3"u8));
        // Beyond long, as PHP: a float.
        Assert.IsType<double>(ClientRequest.JsonToPhp("18446744073709551616"u8));

        var array = Assert.IsType<PhpArray>(ClientRequest.JsonToPhp("""{"count":5,"ratio":0.5,"list":[1,2.0]}"""u8));
        Assert.IsType<long>(array["count"]);
        Assert.IsType<double>(array["ratio"]);
        var list = Assert.IsType<PhpArray>(array["list"]);
        Assert.IsType<long>(list[0L]);
        Assert.IsType<double>(list[1L]);
    }
}
