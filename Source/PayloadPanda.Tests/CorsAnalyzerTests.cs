using PayloadPanda.Models;
using PayloadPanda.Services;

namespace PayloadPanda.Tests;

public class CorsAnalyzerTests
{
    [Theory]
    [InlineData("Accept", "text/html", "")]
    [InlineData("Accept", "application/json; profile=\"v2\"", "accept")]
    [InlineData("Accept-Language", "en-US, fr;q=0.7", "")]
    [InlineData("Content-Language", "en_US", "content-language")]
    [InlineData("Content-Type", "text/plain; charset=utf-8", "")]
    [InlineData("Content-Type", "text/plain; charset=\"utf-8\"", "content-type")]
    [InlineData("Range", "bytes=0-", "")]
    [InlineData("Range", "bytes=01-01", "")]
    [InlineData("Range", "bytes=-500", "range")]
    [InlineData("Range", "bytes=2-1", "range")]
    [InlineData("Range", "bytes=0-1,2-3", "range")]
    [InlineData("Range", "bytes=0 - 1", "range")]
    [InlineData("Range", "bytes=0-1\0", "range")]
    public void Requested_headers_use_fetch_value_rules(string name, string value, string expected) =>
        Assert.Equal(expected, CorsAnalyzer.RequestedHeaderNames([new(name, value)]));

    [Fact]
    public void Safelisted_values_have_individual_and_aggregate_size_limits()
    {
        var safe = new KeyValuePair<string, string>("Accept", new string('a', 128));
        Assert.Empty(CorsAnalyzer.RequestedHeaderNames(Enumerable.Repeat(safe, 8)));
        Assert.Equal("accept", CorsAnalyzer.RequestedHeaderNames(Enumerable.Repeat(safe, 9)));
        Assert.Equal("accept", CorsAnalyzer.RequestedHeaderNames([new("Accept", new string('a', 129))]));
    }

    private const string Origin = "https://app.example.com";

    private static ResponseModel Response(params (string Key, string Value)[] headers) => new()
    {
        StatusCode = 204,
        ReasonPhrase = "No Content",
        Headers = headers.Select(h => new KeyValuePair<string, string>(h.Key, h.Value)).ToList()
    };

    private static CorsCheck Check(CorsAnalysisResult result, string label) => Assert.Single(result.Checks, c => c.Label == label);

    [Fact]
    public void Allow_headers_sent_as_several_lines_are_combined()
    {
        var response = Response(
            ("Access-Control-Allow-Origin", Origin),
            ("Access-Control-Allow-Methods", "PUT"),
            ("Access-Control-Allow-Headers", "Content-Type"),
            ("Access-Control-Allow-Headers", "X-Trace"));

        var result = CorsAnalyzer.Analyze(Origin, "PUT", "content-type, x-trace", false, isPreflight: true, response);

        Assert.True(result.Passed, string.Join("; ", result.Checks.Select(c => c.Detail)));
    }

    [Fact]
    public void Wildcard_allow_headers_never_covers_authorization()
    {
        var response = Response(
            ("Access-Control-Allow-Origin", "*"),
            ("Access-Control-Allow-Methods", "*"),
            ("Access-Control-Allow-Headers", "*"));

        var result = CorsAnalyzer.Analyze(Origin, "PUT", "authorization, x-trace", false, isPreflight: true, response);

        var headers = Check(result, "Access-Control-Allow-Headers");
        Assert.Equal(CorsCheckStatus.Fail, headers.Status);
        Assert.Contains("authorization", headers.Detail);
        Assert.DoesNotContain("x-trace", headers.Detail);
        Assert.Equal(CorsCheckStatus.Pass, Check(result, "Access-Control-Allow-Methods").Status);
    }

    [Fact]
    public void Wildcards_are_literal_for_credentialed_requests()
    {
        var response = Response(
            ("Access-Control-Allow-Origin", Origin),
            ("Access-Control-Allow-Credentials", "true"),
            ("Access-Control-Allow-Methods", "*"),
            ("Access-Control-Allow-Headers", "*"));

        var result = CorsAnalyzer.Analyze(Origin, "PUT", "x-trace", includeCredentials: true, isPreflight: true, response);

        Assert.False(result.Passed);
        Assert.Equal(CorsCheckStatus.Fail, Check(result, "Access-Control-Allow-Methods").Status);
        Assert.Equal(CorsCheckStatus.Fail, Check(result, "Access-Control-Allow-Headers").Status);
    }

    [Theory]
    [InlineData("POST", CorsCheckStatus.Pass)]
    [InlineData("GET", CorsCheckStatus.Pass)]
    [InlineData("DELETE", CorsCheckStatus.Fail)]
    public void Safelisted_methods_need_not_be_listed(string method, CorsCheckStatus expected)
    {
        var response = Response(
            ("Access-Control-Allow-Origin", Origin),
            ("Access-Control-Allow-Methods", "PUT"));

        var result = CorsAnalyzer.Analyze(Origin, method, "", false, isPreflight: true, response);

        Assert.Equal(expected, Check(result, "Access-Control-Allow-Methods").Status);
    }

    [Fact]
    public void Origin_comparison_is_case_sensitive()
    {
        var response = Response(("Access-Control-Allow-Origin", "https://App.Example.com"));

        var result = CorsAnalyzer.Analyze(Origin, "GET", "", false, isPreflight: false, response);

        Assert.False(result.Passed);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", false)]
    public void Allow_credentials_must_be_exactly_true(string value, bool passes)
    {
        var response = Response(
            ("Access-Control-Allow-Origin", Origin),
            ("Access-Control-Allow-Credentials", value));

        var result = CorsAnalyzer.Analyze(Origin, "GET", "", includeCredentials: true, isPreflight: false, response);

        Assert.Equal(passes, result.Passed);
    }

    [Fact]
    public void Wildcard_origin_with_credentials_fails()
    {
        var response = Response(
            ("Access-Control-Allow-Origin", "*"),
            ("Access-Control-Allow-Credentials", "true"));

        var result = CorsAnalyzer.Analyze(Origin, "GET", "", includeCredentials: true, isPreflight: false, response);

        Assert.Equal(CorsCheckStatus.Fail, Check(result, "Credentials + wildcard").Status);
    }
}
