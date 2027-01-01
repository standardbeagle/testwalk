using System.Collections.Immutable;
using Testwalk.Config;
using Testwalk.Drivers;
using Testwalk.Engine;

namespace Testwalk.Tests;

/// <summary>What an item of <c>--select</c> means: among the tests a driver lists, and as the filters of a <c>run</c> tier's runner.</summary>
public sealed class TestSelectionTests : IDisposable
{
    private readonly string _repo = Directory.CreateTempSubdirectory("testwalk-selection-").FullName;

    public void Dispose() => Directory.Delete(_repo, recursive: true);

    private void Write(string path, string text)
    {
        var full = Path.Combine(_repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private string Full(string path) => Path.Combine(Path.GetFullPath(_repo), path.Replace('/', Path.DirectorySeparatorChar));

    private string[] Chosen(params string[] items) =>
        [.. TestSelection.Read(_repo, items).Of([
            new("pay.adds", "adds", "src/pay/add_test.x"), new("pay.takes", "takes", "src/pay/take_test.x"),
            new("payroll.runs", "runs", "src/payroll/run_test.x"), new("src/pay/nofile", "nofile")]).Select(t => t.Id)];

    [Fact]
    public void A_file_selects_the_tests_it_holds_and_a_folder_those_under_it()
    {
        Write("src/pay/add_test.x", "");
        Write("src/payroll/run_test.x", "");

        Assert.Equal(["pay.adds"], Chosen("src/pay/add_test.x"));
        Assert.Equal(["pay.adds"], Chosen("./src/pay/add_test.x"));
        Assert.Equal(["pay.adds"], Chosen(Full("src/pay/add_test.x")));
        // Not payroll, whose path only begins the same; a test of no known file is found by its id.
        Assert.Equal(["pay.adds", "pay.takes", "src/pay/nofile"], Chosen("src/pay/"));
        Assert.Equal(["pay.adds", "pay.takes", "payroll.runs", "src/pay/nofile"], Chosen("."));
        Assert.Equal(["pay.adds", "payroll.runs"], Chosen("src/pay/add_test.x", "runs"));
    }

    [Fact]
    public void An_item_that_names_no_file_matches_id_and_name()
    {
        Assert.Equal(["pay.adds"], Chosen("adds"));
        Assert.Equal(["pay.adds", "pay.takes"], Chosen("pay."));
        Assert.Empty(Chosen("src/gone_test.x"));
    }

    // Null when the tier owns none of the items.
    private string[] Filters(string runner, string tests, string[] run, params string[] items) =>
        RunnerFilter.Of(new TierRunner(runner, [PathGlob.TryParse(tests, out _)!]), _repo, [.. run], TestSelection.Read(_repo, items))?.ToArray()!;

    private void DotnetFiles()
    {
        Write("tests/Api/OrderTests.cs", """
            namespace Shop.Tests;
            public class OrderTests
            {
                [Fact] public void Creates() { }
                [Theory, InlineData(1)] public async Task Holds(int n) { }
                [Fact(DisplayName = "an order ships once")]
                public void Ships() { }
                public class WhenPaid { [Fact] public void Closes() { } }
            }
            """);
        Write("tests/Api/CartTests.cs", "namespace Shop.Tests { public class CartTests { [Fact] public void Empties() { } } }");
    }

    [Fact]
    public void Dotnet_on_the_testing_platform_is_kept_to_methods()
    {
        DotnetFiles();
        string[] run = ["dotnet", "test", "--project", "tests/Api", "--ignore-exit-code", "8"];
        string[] Of(params string[] items) => Filters("dotnet", "tests/**/*.cs", run, items)[run.Length..];

        Assert.Equal(["--filter-method", "Shop.Tests.CartTests.*", "--filter-method", "Shop.Tests.CartTests+*"], Of("tests/Api/CartTests.cs"));
        Assert.Contains("Shop.Tests.OrderTests.*", Of("tests/Api"));
        // As the TRX names them: a fact, a theory's case, a nested class's, and one with a name of its own.
        Assert.Equal(["--filter-method", "Shop.Tests.OrderTests.Creates"], Of("Shop.Tests.OrderTests.Creates"));
        Assert.Equal(["--filter-method", "Shop.Tests.OrderTests.Holds"], Of("Shop.Tests.OrderTests.Holds(n: 1)"));
        Assert.Equal(["--filter-method", "Shop.Tests.OrderTests+WhenPaid.Closes"], Of("Shop.Tests.OrderTests+WhenPaid.Closes"));
        Assert.Equal(["--filter-method", "*OrderTests.Ships"], Of("an order ships once"));
        Assert.Equal(["--filter-method", "*.Creates"], Of("Creates"));
        Assert.Null(Filters("dotnet", "tests/**/*.cs", run, "Other.Tests.Gone.Creates"));
    }

    [Fact]
    public void Dotnet_on_vstest_gets_one_filter_beside_the_tier_s_own()
    {
        DotnetFiles();

        Assert.Equal(["dotnet", "test", "tests/Api", "--filter", "FullyQualifiedName=Shop.Tests.OrderTests.Holds", "--", "xUnit.MaxParallelThreads=2"],
            Filters("dotnet", "tests/**/*.cs", ["dotnet", "test", "tests/Api", "--", "xUnit.MaxParallelThreads=2"], "Shop.Tests.OrderTests.Holds(n: 1)"));
        Assert.Equal(["dotnet", "test", "--filter", "(Tier!=Slow)&(FullyQualifiedName~Shop.Tests.CartTests.|FullyQualifiedName~Shop.Tests.CartTests+)"],
            Filters("dotnet", "tests/**/*.cs", ["dotnet", "test", "--filter", "Tier!=Slow"], "tests/Api/CartTests.cs"));
    }

    [Fact]
    public void Go_is_kept_to_top_level_tests()
    {
        Write("pay/pay_test.go", "package pay\n\nfunc TestAdds(t *testing.T) {}\nfunc helper() {}\nfunc FuzzSum(f *testing.F) {}\n");
        string[] Of(string item) => Filters("go", "**/*_test.go", ["go", "test", "./..."], item)?[3..]!;

        Assert.Equal(["-run", "^(TestAdds|FuzzSum)$"], Of("pay/pay_test.go"));
        Assert.Equal(["-run", "^(TestAdds)$"], Of("example.com/shop/pay.TestAdds"));
        Assert.Equal(["-run", "^(TestAdds)$"], Of("example.com/shop/pay.TestAdds/with_1.5/twice"));
        Assert.Null(Of("example.com/shop/pay.TestGone"));
    }

    private void GtestFiles() => Write("cpp/math_test.cpp", """
        TEST(Math, Adds) {}
        TEST_P(Ranges, Holds) {}
        TYPED_TEST(Boxes, Opens) {}
        """);

    [Fact]
    public void Gtest_is_kept_to_suites_and_their_instances()
    {
        GtestFiles();
        string[] Of(string item) => Filters("gtest", "cpp/*_test.cpp", ["build/math"], item)?[1..]!;

        Assert.Equal(["--gtest_filter=Math.Adds:*/Ranges.Holds/*:Ranges.Holds/*:Boxes/*.Opens"], Of("cpp/math_test.cpp"));
        Assert.Equal(["--gtest_filter=Math.Adds"], Of("Math.Adds"));
        Assert.Equal(["--gtest_filter=Small/Ranges.Holds/0"], Of("Small/Ranges.Holds/0"));
        Assert.Equal(["--gtest_filter=Boxes/0.Opens"], Of("Boxes/0.Opens"));
        Assert.Null(Of("Math.Gone"));
    }

    [Fact]
    public void Ctest_is_kept_to_names_which_its_junit_has_twice()
    {
        GtestFiles();
        Write("cpp/CMakeLists.txt", "add_test(NAME smoke-run COMMAND smoke)\nadd_test(NAME \"all (spaced)\" COMMAND smoke)\n");
        string[] Of(string item) => Filters("ctest", "cpp/*", ["ctest"], item)?[1..]!;

        Assert.Equal(["-R", @"^(smoke-run|all\ \(spaced\))$"], Of("cpp/CMakeLists.txt"));
        Assert.Equal(["-R", @"^(Math\.Adds|.*Ranges\.Holds/.*|.*Boxes/.*\.Opens.*|.*Boxes\.Opens<.*)$"], Of("cpp/math_test.cpp"));
        Assert.Equal(["-R", "^(smoke-run)$"], Of("smoke-run.smoke-run"));
        Assert.Equal(["-R", @"^(Math\.Adds)$"], Of("Math.Adds.Math.Adds"));
        Assert.Equal(["-R", @"^(Small/Ranges\.Holds/0)$"], Of("Small/Ranges.Holds/0.Small/Ranges.Holds/0"));
        // CMake names a parameterised test by its printed value and a typed one by its type.
        Assert.Equal(["-R", @"^(Small/Ranges\.Holds/1\.5)$"], Of("Small/Ranges.Holds/1.5.Small/Ranges.Holds/1.5"));
        Assert.Equal(["-R", @"^(Boxes\.Opens<int>)$"], Of("Boxes.Opens<int>.Boxes.Opens<int>"));
        Assert.Null(Of("gone.gone"));
        // A project's own CMake function may name a test, so any whole word of the file counts.
        Write("cpp/more.cmake", "shop_test(till-opens till.cpp)\n");
        Assert.Equal(["-R", "^(till-opens)$"], Of("till-opens.till-opens"));
        Assert.Null(Of("till.till-opens"));
        // A suite and a test of one name are not a name printed twice.
        Write("cpp/twin_test.cpp", "TEST(Twin, Twin) {}\n");
        Assert.Equal(["-R", @"^(Twin\.Twin)$"], Of("Twin.Twin"));
    }

    [Fact]
    public void Vitest_takes_the_file_and_the_title()
    {
        Write("web/src/cart.test.ts", "describe('cart', () => { it('adds (two)', () => {}) })");
        Write("web/src/old/cart.test.ts", "it('keeps', () => {})");
        string[] Of(params string[] items) => Filters("vitest", "web/**/*.test.ts", ["vitest", "run"], items)?[2..]!;

        Assert.Equal([Full("web/src/cart.test.ts")], Of("web/src/cart.test.ts"));
        Assert.Equal([Full("web/src/cart.test.ts"), Full("web/src/old/cart.test.ts")], Of("web"));
        // Its JUnit names the file from the project's folder; the title is matched as Vitest joins it, by spaces.
        var byReport = Of("src/cart.test.ts.cart > adds (two)");
        Assert.Equal(["--testNamePattern", Full("web/src/cart.test.ts")], [byReport[0], byReport[2]]);
        Assert.Matches(byReport[1], "cart adds (two)");
        Assert.DoesNotMatch(byReport[1], "cart adds (two) again");
        Assert.DoesNotMatch(byReport[1], "old cart adds (two)");
        // Without its file, it may be the end of a longer title.
        Assert.Matches(Of("cart > adds (two)")[1], "old cart adds (two)");
        // A whole file beside a title: no pattern, which would hold for the file too.
        Assert.Equal([Full("web/src/old/cart.test.ts"), Full("web/src/cart.test.ts")], Of("web/src/old/cart.test.ts", "cart > adds (two)"));
        Assert.Null(Of("Shop.Tests.OrderTests.Creates"));
    }

    [Fact]
    public void Playwright_takes_the_file_as_an_expression_and_the_title_before_its_tags()
    {
        Write("e2e/tests/pay.spec.ts", "test.describe('pay', () => { test('by card', async () => {}) })");
        string[] Of(string item) => Filters("playwright", "e2e/**/*.spec.ts", ["playwright", "test"], item)?[2..]!;

        var file = Assert.Single(Of("e2e/tests/pay.spec.ts"));
        Assert.Matches(file, Full("e2e/tests/pay.spec.ts").Replace('\\', '/'));
        var byReport = Of("pay.spec.ts.pay › by card");
        Assert.Equal(["--grep", file], [byReport[0], byReport[2]]);
        Assert.Matches(byReport[1], "chromium pay.spec.ts pay by card @smoke");
        Assert.DoesNotMatch(byReport[1], "chromium pay.spec.ts pay by cardboard");
        Assert.DoesNotMatch(byReport[1], "chromium old/pay.spec.ts pay by card");
    }

    [Fact]
    public void Cargo_is_kept_to_modules_and_functions()
    {
        Write("crates/kw/src/money.rs", "#[cfg(test)]\nmod tests {\n  #[test]\n  fn adds() {}\n}\n");
        Write("crates/kw/tests/total.rs", "#[tokio::test]\n#[ignore]\nasync fn totals() {}\nfn helper() {}\n");
        string[] Of(string[] run, params string[] items) => Filters("cargo", "crates/**/*.rs", run, items)[run.Length..];
        string[] cargo = ["cargo", "test", "--workspace"], nextest = ["cargo", "nextest", "run"];

        Assert.Equal(["--", "money::"], Of(cargo, "crates/kw/src/money.rs"));
        Assert.Equal(["--", "totals"], Of(cargo, "crates/kw/tests/total.rs"));
        Assert.Equal(["--", "--exact", "money::tests::adds"], Of(cargo, "money::tests::adds"));
        Assert.Equal(["-E", "test(/^money::/) + test(/(^|::)totals(::|$)/)"], Of(nextest, "crates/kw"));
        Assert.Equal(["-E", "test(=money::tests::adds)"], Of(nextest, "kw.money::tests::adds"));
        Assert.Equal(["-E", "test(=totals)"], Of(nextest, "kw::total.totals"));
        Assert.Null(Filters("cargo", "crates/**/*.rs", nextest, "kw::total.gone"));
    }

    [Fact]
    public void A_tier_owns_only_files_its_globs_match_and_runs_whole_for_one_that_names_no_test()
    {
        Write("pay/pay_test.go", "package pay\n\nfunc TestAdds(t *testing.T) {}\n");
        Write("pay/suite_test.go", "package pay\n\nfunc (s *Suite) Adds() {}\n");
        Write("pay/pay.go", "package pay\n");
        string[] run = ["go", "test", "./..."];

        Assert.Null(Filters("go", "**/*_test.go", run, "pay/pay.go"));
        Assert.Null(Filters("go", "other/*_test.go", run, "pay"));
        Assert.Equal(run, Filters("go", "**/*_test.go", run, "pay/suite_test.go"));
        Assert.Equal(run, Filters("go", "**/*_test.go", run, "pay"));
    }
}
