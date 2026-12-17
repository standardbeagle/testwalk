using Testwalk.Reports;
using Testwalk.Engine;

namespace Testwalk.Tests;

[Trait("Tier", "Unit")]
public sealed class RouteRecordsTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"worktrack-routes-{Guid.NewGuid():N}.jsonl");

    public void Dispose() => File.Delete(_file);

    [Fact]
    public void Each_line_is_a_record_with_its_path_turned_into_a_route()
    {
        File.WriteAllText(_file, """
            {"test":"Cart > adds","method":"GET","path":"/carts/42/items","ms":12.5}

            {"test":null,"method":"POST","path":"/carts","ms":3}
            """);

        RouteRecord[] expected = [new(1, "Cart > adds", "GET", "/carts/{id}/items", 12.5), new(3, null, "POST", "/carts", 3)];
        Assert.Equal(expected, RouteRecords.Read(_file));
    }

    private const string Counted = "\"test\":null,\"method\":\"GET\",\"path\":\"/a\",\"ms\":1,";

    [Fact]
    public void A_record_may_carry_what_its_request_cost_the_database()
    {
        File.WriteAllText(_file, """
            {"test":"lists","method":"GET","path":"/a","ms":1,"statements":3,"rows_read":10,"rows_written":2,"write_statements":1,"repeat_reads":1}
            """);

        var record = Assert.Single(RouteRecords.Read(_file));

        Assert.Equal(new QueryCounts(3, 10, 2, 1, 1), record.Counts);
        Assert.Equal(2, record.Counts!.Reads);
    }

    [Theory]
    [InlineData("\"statements\":3", "not exactly test, method, path, ms, with or without all of statements, rows_read, rows_written, write_statements, repeat_reads")]
    [InlineData("\"statements\":-1,\"rows_read\":0,\"rows_written\":0,\"write_statements\":0,\"repeat_reads\":0", "gives statements as no whole number at least 0")]
    [InlineData("\"statements\":1.5,\"rows_read\":0,\"rows_written\":0,\"write_statements\":0,\"repeat_reads\":0", "gives statements as no whole number at least 0")]
    [InlineData("\"statements\":\"1\",\"rows_read\":0,\"rows_written\":0,\"write_statements\":0,\"repeat_reads\":0", "gives statements as no whole number at least 0")]
    [InlineData("\"statements\":1,\"rows_read\":0,\"rows_written\":0,\"write_statements\":2,\"repeat_reads\":0", "counts 2 write statements among its 1 statements")]
    [InlineData("\"statements\":2,\"rows_read\":0,\"rows_written\":0,\"write_statements\":1,\"repeat_reads\":2", "counts 2 repeat reads among its 1 reads")]
    [InlineData("\"statements\":1,\"rows_read\":0,\"rows_written\":5,\"write_statements\":0,\"repeat_reads\":0", "counts 5 rows written by no write statement")]
    [InlineData("\"statements\":1,\"rows_read\":5,\"rows_written\":0,\"write_statements\":1,\"repeat_reads\":0", "counts 5 rows read by no read")]
    public void Counts_that_are_partial_or_contradict_themselves_are_unreadable_naming_the_line(string fields, string fragment)
    {
        File.WriteAllText(_file, "{" + Counted + fields + "}\n");

        var e = Assert.Throws<CheckUnreadableException>(() => RouteRecords.Read(_file));
        Assert.StartsWith("routes.jsonl line 1 ", e.Message);
        Assert.Contains(fragment, e.Message);
    }

    [Fact]
    public void A_tier_whose_tests_wrote_no_record_has_none() => Assert.Empty(RouteRecords.Read(_file));

    [Theory]
    [InlineData("/carts/42", "/carts/{id}")]
    [InlineData("/u/0f8fad5b-d9cb-469f-a165-70867728950e/x", "/u/{id}/x")]
    [InlineData("/runs/01m3exe1z8rd75847encwdmryk", "/runs/{id}")]
    [InlineData("/blobs/0123456789abcdef", "/blobs/{id}")]
    [InlineData("/blobs/0123456789abcde", "/blobs/0123456789abcde")]
    [InlineData("/health", "/health")]
    [InlineData("/v2/carts", "/v2/carts")]
    [InlineData("/", "/")]
    public void Digits_uuids_ulids_and_long_hex_segments_become_id(string path, string route) =>
        Assert.Equal(route, RouteRecords.Route(path));

    [Theory]
    [InlineData("{\"test\":null,\"method\":\"GET\",\"path\":\"/a\"", "is not JSON")]
    [InlineData("[1]", "is a JSON array, not an object")]
    [InlineData("{\"test\":null,\"method\":\"GET\",\"path\":\"/a\"}", "has the keys test, method, path, not exactly test, method, path, ms")]
    [InlineData("{\"test\":null,\"method\":\"GET\",\"path\":\"/a\",\"ms\":1,\"status\":200}", "not exactly test, method, path, ms")]
    [InlineData("{\"test\":7,\"method\":\"GET\",\"path\":\"/a\",\"ms\":1}", "gives test as neither a test's name nor null")]
    [InlineData("{\"test\":\"\",\"method\":\"GET\",\"path\":\"/a\",\"ms\":1}", "gives test as neither")]
    [InlineData("{\"test\":null,\"method\":\"\",\"path\":\"/a\",\"ms\":1}", "gives no method")]
    [InlineData("{\"test\":null,\"method\":\"GET\",\"path\":\"http://h/a\",\"ms\":1}", "gives a path that does not start with /")]
    [InlineData("{\"test\":null,\"method\":\"GET\",\"path\":\"/a\",\"ms\":-1}", "gives ms as no number")]
    [InlineData("{\"test\":null,\"method\":\"GET\",\"path\":\"/a\",\"ms\":\"3\"}", "gives ms as no number")]
    public void A_line_that_is_not_exactly_a_record_is_unreadable_naming_its_line(string line, string fragment)
    {
        File.WriteAllText(_file, "{\"test\":null,\"method\":\"GET\",\"path\":\"/ok\",\"ms\":1}\n" + line + "\n");

        var e = Assert.Throws<CheckUnreadableException>(() => RouteRecords.Read(_file));
        Assert.StartsWith("routes.jsonl line 2 ", e.Message);
        Assert.Contains(fragment, e.Message);
    }
}
