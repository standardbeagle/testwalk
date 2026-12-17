using Testwalk.Reports;
using Testwalk.Engine;

namespace Testwalk.Tests;

[Trait("Tier", "Unit")]
public sealed class CredentialScanTests : IDisposable
{
    private const string Value = "pg-app-0123456789abcdef";

    private readonly string _directory = Directory.CreateTempSubdirectory("worktrack-scan-").FullName;
    private readonly CredentialScan _scan = new(new RunValues([new RunSecret("pg.app_password", Value)]));

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void A_secret_in_an_output_is_named_by_its_place_and_name_once()
    {
        _scan.Text("the output of tier 'unit'", $"connecting with {Value}\nagain {Value}");
        _scan.Text("the output of tier 'unit'", Value);
        _scan.Text("the output of tier 'lint'", "nothing here");

        var finding = Assert.Single(_scan.Findings());
        Assert.Equal("the output of tier 'unit' holds the secret pg.app_password", finding.Message);
        Assert.DoesNotContain(Value, finding.Message + finding.Fix);
    }

    // The file is read in 64 KiB chunks; a value split across two is found whole.
    [Fact]
    public void A_secret_split_across_two_chunks_of_a_file_is_found()
    {
        var path = Path.Combine(_directory, "big.log");
        File.WriteAllText(path, new string('x', 64 * 1024 - 5) + Value + new string('y', 70_000));
        File.WriteAllText(Path.Combine(_directory, "clean.log"), new string('x', 200_000));

        _scan.FilesIn(_directory, "*.log", file => $".tman/{file}");

        Assert.Equal(".tman/big.log holds the secret pg.app_password", Assert.Single(_scan.Findings()).Message);
    }

    [Fact]
    public void The_run_s_answer_quotes_a_secret_only_by_its_name()
    {
        CheckResult failed = new CheckResult.Fail([new Finding("unit", $"failed, exit 1: {Value}", "fix")]);

        Assert.Equal("failed, exit 1: <pg.app_password>", Assert.Single(((CheckResult.Fail)_scan.Redact(failed)).Findings).Message);
        Assert.Equal("cannot read <pg.app_password>", ((CheckResult.Unreadable)_scan.Redact(new CheckResult.Unreadable($"cannot read {Value}"))).Reason);
    }
}
