using System.Net;

namespace OneImage.Web.Tests;

public class HostileQueryTests
{
    // Values that overflow int, are not numbers or sit at the edge of double: all are refused up front, on every runtime.
    [Theory]
    [InlineData("width=99999999999")]
    [InlineData("width=2147483647")]
    [InlineData("width=2147483648")]
    [InlineData("height=-2147483648")]
    [InlineData("width=1e308")]
    [InlineData("width=NaN")]
    [InlineData("width=10&quality=1e10")]
    [InlineData("width=10&quality=NaN")]
    [InlineData("width=10&focus=NaN,NaN")]
    [InlineData("width=10&height=10&fit=cover&focus=1e308,1e308")]
    [InlineData("width=10&height=10&focus=-1e308,0")]
    [InlineData("width=10&height=10&focus=Infinity,0")]
    public async Task HugeOrNonNumericValuesAreBadRequests(string query)
    {
        await using WebFixture f = await WebFixture.StartAsync();
        f.AddImage("a.jpg", WebFixture.MakeImage(200, 100));
        HttpResponseMessage r = await f.Client.GetAsync("/a.jpg?" + query);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal(0, f.Processed);
    }

    // The largest legal box with the extreme aspect ratios and focus points that stay inside the limits must still be answered
    // (or refused for size), never fail with a server error.
    [Theory]
    [InlineData("width=4096&height=1&rmode=min&upscale=true")]
    [InlineData("width=1&height=4096&rmode=min&upscale=true")]
    [InlineData("width=4096&height=4096&rmode=min&upscale=true")]
    [InlineData("width=4096&height=1&focus=1,1&upscale=true")]
    [InlineData("width=1&height=4096&focus=0,0&upscale=true")]
    public async Task ExtremeLegalBoxesNeverCauseServerErrors(string query)
    {
        await using WebFixture f = await WebFixture.StartAsync();
        f.AddImage("a.jpg", WebFixture.MakeImage(200, 100));
        HttpResponseMessage r = await f.Client.GetAsync("/a.jpg?" + query);
        Assert.True((int)r.StatusCode < 500, "status " + (int)r.StatusCode);
    }
}
