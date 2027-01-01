using System.Text.RegularExpressions;
using Testwalk.Engine;
using Testwalk.Config;
using Testwalk.Tests;

namespace Testwalk.Tests;

[Trait("Tier", "Unit")]
public sealed partial class TestPlanFileTests
{
    // The design's example is the file a project copies from: it must be one the reader accepts.
    [Fact]
    public void The_design_s_example_file_is_read_whole()
    {
        var design = File.ReadAllText(RepoFiles.FullPath("docs/config.md"));
        var section = design[design.IndexOf("## The configuration file", StringComparison.Ordinal)..];
        var example = KdlBlock().Match(section).Groups[1].Value;

        var plan = TestPlanFile.Read(example);

        Assert.Equal(["unit", "integration", "scenario", "web", "e2e", "ops"], plan.Tiers.Select(t => t.Name));
        Assert.Equal(2, plan.Builds.Length);
        Assert.NotNull(plan.Postgres);
        Assert.NotNull(plan.Keycloak);
        Assert.NotNull(plan.Serve);
        Assert.True(plan.Tiers.Single(t => t.Name == "ops").NamedOnly);
    }

    [Fact]
    public void Every_node_s_value_is_read_into_the_plan()
    {
        var plan = TestPlanFile.Read("""
            budget "2m"
            setup-budget "15s"
            build "make" "all"
            postgres "18" {
              migrate "migrate" "--database" "{pg.database}"
              schema "migrations/**" "schema.sql"
              app-role "app"
            }
            serve "app" "--port" "{app.port}" {
              ready "/health"
              ready-every "50ms"
              stop-grace "5s"
              env "APP_DB" "{pg.app_url}"
            }
            tier "unit" {
              run "dotnet" "test" "--results-directory" "{reports}"
              select "--filter-method" "{select}"
              reports "trx"
              floor 1000
              budget "5s"
            }
            tier "web" {
              needs "postgres" "serve"
              run "npm" "test" "--" "--outputFile={reports}/vitest.xml" "{app.url}"
              select "{select}"
              select-join "|"
              reports "junit"
              route-p95 "50ms"
              per-call "2s"
              bundle "dist" "200kB"
              playwright "e2e"
              named-only
              query-cost
            }
            """);

        Assert.Equal("2m", plan.Budget?.ToString());
        Assert.Equal("15s", plan.SetupBudget?.ToString());
        Assert.Equal<string>(["make", "all"], plan.Builds.Single().Argv);
        Assert.Equal<string>(["migrations/**", "schema.sql"], plan.Postgres!.Schema);
        Assert.Equal("app", plan.Postgres.AppRole);
        Assert.Equal("/health", plan.Serve!.Ready);
        Assert.Equal(TimeSpan.FromMilliseconds(50), plan.Serve.ReadyEvery);
        Assert.Equal(TimeSpan.FromSeconds(5), plan.Serve.StopGrace);
        Assert.Equal(new KeyValuePair<string, string>("APP_DB", "{pg.app_url}"), plan.Serve.Environment.Single());

        var unit = plan.Tiers[0];
        Assert.Equal(TestReport.Trx, unit.Reports);
        Assert.Equal(1000, unit.Floor);
        Assert.Equal("5s", unit.Budget?.ToString());
        Assert.Equal<string>(["--filter-method", "{select}"], unit.Select);
        Assert.Null(unit.SelectJoin);
        Assert.False(unit.NamedOnly);
        Assert.Equal(15, unit.Line);

        var web = plan.Tiers[1];
        Assert.Equal<TestService>([TestService.Postgres, TestService.Serve], web.Needs);
        Assert.Equal("|", web.SelectJoin);
        Assert.Equal(TestReport.Junit, web.Reports);
        Assert.Equal(TimeSpan.FromMilliseconds(50), web.RouteP95);
        Assert.Equal(TimeSpan.FromSeconds(2), web.PerCall);
        Assert.Equal(new BundleLimit("dist", 200_000), web.Bundle);
        Assert.Equal("e2e", web.Playwright);
        Assert.Null(unit.Playwright);
        Assert.True(web.NamedOnly);
        Assert.True(web.QueryCost);
        Assert.False(unit.QueryCost);
    }

    [Fact]
    public void A_tier_that_needs_keycloak_names_its_realm_s_issuers()
    {
        var plan = TestPlanFile.Read("""
            keycloak "26" {
              realm "realm.json"
            }
            tier "sso" {
              needs "keycloak"
              run "check" "{oidc.issuer}" "{oidc.https_issuer}"
              reports "none"
            }
            """);

        Assert.Equal<string>(["check", "{oidc.issuer}", "{oidc.https_issuer}"], plan.Tiers.Single().Run.Argv);
    }

    // The module nodes are the project's map: each module's paths, names, tests and uses, in file order.
    [Fact]
    public void A_file_s_modules_are_read_into_the_plan()
    {
        var plan = TestPlanFile.Read(Unit + """
            module "rates" {
              paths "src/Rates/**"
              names "App.Rates"
              tests "tests/Rates/**"
            }
            module "billing" {
              paths "src/Billing/**" "src/Invoices/**"
              names "App.Billing" "App.Invoices"
              tests "tests/Billing/**"
              uses "rates"
              models "docs/specs/*/models/invoice.kdl"
            }
            """);

        Assert.Equal(["rates", "billing"], plan.Modules.Modules.Select(m => m.Name));
        var billing = plan.Modules.Named("billing")!;
        Assert.Equal(["src/Billing/**", "src/Invoices/**"], billing.Paths.Select(g => g.Pattern));
        Assert.Equal(["App.Billing", "App.Invoices"], billing.Names.ToArray());
        Assert.Equal(["tests/Billing/**"], billing.Tests.Select(g => g.Pattern));
        Assert.Equal(["rates"], billing.Uses.ToArray());
        Assert.Equal(["docs/specs/*/models/invoice.kdl"], billing.Models.Select(g => g.Pattern));
        Assert.Empty(plan.Modules.Named("rates")!.Models);
        Assert.Equal("billing", plan.Modules.Owner("src/Invoices/Pdf.cs")?.Name);
        Assert.Null(plan.Modules.Owner("src/Shared/Clock.cs"));
    }

    [Fact]
    public void A_driver_tier_marks_the_groups_that_run_alone_and_those_whose_parts_may_run_side_by_side()
    {
        var marks = TestPlanFile.Read("tier \"unit\" {\n  driver \"go\"\n  alone \"**/daemon\" \"**/cmd/**\"\n  side-by-side \"**/parser\"\n}\n").Tiers[0].Marks;

        Assert.True(marks.RunsAlone("example.com/x/daemon"));
        Assert.True(marks.RunsAlone("example.com/x/cmd/serve"));
        Assert.False(marks.RunsAlone("example.com/x/parser"));
        Assert.True(marks.RunsSideBySide("example.com/x/parser"));
    }

    [Fact]
    public void A_file_with_no_module_has_an_empty_map() => Assert.True(TestPlanFile.Read(Unit).Modules.IsEmpty);

    private const string Unit = "tier \"unit\" {\n  run \"x\"\n  reports \"junit\"\n}\n";
    private const string Serve = "serve \"app\" {\n  ready \"/health\"\n  ready-every \"soon\"\n  stop-grace \"5s\"\n}\n";
    private const string Postgres = "postgres \"18\" {\n  migrate \"m\"\n  schema \"s\"\n  app-role \"app\"\n}\n";

    // Each refusal names the line the defect is on, so a project fixes it without reading the reader.
    [Theory]
    [InlineData(Unit + "frobnicate \"x\"", 5, "'frobnicate' is not a node the top level takes")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"junit\"\n  retries 3\n}", 4, "'retries' is not a node tier 'unit' takes")]
    [InlineData("budget\n" + Unit, 1, "budget needs a value")]
    [InlineData("budget \"2m\" \"3m\"\n" + Unit, 1, "budget takes one value, not 2")]
    [InlineData("budget \"2 minutes\"\n" + Unit, 1, "budget '2 minutes' is not a duration")]
    [InlineData("budget \"2m\"\nbudget \"3m\"\n" + Unit, 2, "budget is given twice (first on line 1)")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"junit\"\n  bundle \"dist\" \"200KB\"\n}", 4, "'200KB' is not a size")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"junit\"\n  bundle \"../web/dist\" \"200kB\"\n}", 4, "bundle '../web/dist' is not a directory inside the repository")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"junit\"\n  bundle \"/srv/dist\" \"200kB\"\n}", 4, "bundle '/srv/dist' is not a directory inside the repository")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"junit\"\n  playwright \"../e2e\"\n}", 4, "playwright '../e2e' is not a directory inside the repository")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"junit\"\n  playwright \"e2e\" \"web\"\n}", 4, "playwright takes one value, not 2")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"junit\"\n  route-p95 \"fast\"\n}", 4, "route-p95 'fast' is not a duration")]
    [InlineData("tier \"unit\" {\n  run \"x\" \"{pg.app_user}\"\n  reports \"junit\"\n}", 2, "'{pg.app_user}' names postgres, which this file does not declare")]
    [InlineData(Postgres + "tier \"unit\" {\n  run \"x\" \"{pg.app_user}\"\n  reports \"junit\"\n}", 7, "which tier 'unit' does not need")]
    // A secret on a command line is readable by every process on the host while the command runs.
    [InlineData(Postgres + "tier \"unit\" {\n  needs \"postgres\"\n  run \"x\" \"--db={pg.app_url}\"\n  reports \"junit\"\n}", 8, "'{pg.app_url}' is a secret, and a command line is readable by every process on the host while it runs; read TESTWALK_TEST_PG_APP_URL from the environment")]
    [InlineData(Postgres + "tier \"unit\" {\n  needs \"postgres\"\n  run \"x\"\n  select \"{select}\" \"{pg.owner_password}\"\n  reports \"junit\"\n}", 9, "'{pg.owner_password}' is a secret")]
    [InlineData("postgres \"18\" {\n  migrate \"m\" \"{pg.owner_url}\"\n  schema \"s\"\n}\n" + Unit, 2, "read TESTWALK_TEST_PG_OWNER_URL from the environment")]
    [InlineData("postgres \"18\" {\n  migrate \"m\" \"{pg.app_url}\"\n  schema \"s\"\n}\n" + Unit, 2, "stands for the run's app role, which does not exist while the migrations build the template")]
    [InlineData("setup-budget \"5s\"\nkeycloak \"26\" {\n  realm \"r.json\"\n}\nserve \"app\" \"{oidc.client_secret}\" {\n  ready \"/health\"\n  ready-every \"50ms\"\n  stop-grace \"5s\"\n}\n" + Unit, 5, "read TESTWALK_TEST_OIDC_CLIENT_SECRET from the environment, or pass it to serve as an env value")]
    [InlineData("tier \"unit\" {\n  needs \"keycloak\"\n  run \"x\"\n  reports \"junit\"\n}", 2, "tier 'unit' needs keycloak, which this file does not declare")]
    [InlineData("tier \"unit\" {\n  needs \"redis\"\n  run \"x\"\n  reports \"junit\"\n}", 2, "'redis' is not a service")]
    [InlineData("tier \"unit\" {\n  run \"x\" \"{nope}\"\n  reports \"junit\"\n}", 2, "'{nope}' is not a placeholder")]
    [InlineData("tier \"unit\" {\n  run \"x\" \"{select}\"\n  reports \"junit\"\n}", 2, "'{select}' stands only in a tier's select")]
    [InlineData("build \"make\" \"{reports}\"\n" + Unit, 1, "a build runs before any service or tier, so it takes no placeholder")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n}", 1, "tier 'unit' has no `reports`")]
    [InlineData("tier \"unit\" {\n  reports \"junit\"\n}", 1, "tier 'unit' has no `run`")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"xml\"\n}", 3, "reports 'xml' is not trx, junit or none")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"none\"\n  floor 10\n}", 4, "this tier declares reports \"none\"")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"junit\"\n  floor 0\n}", 4, "floor takes one whole number")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"none\"\n  per-call \"50ms\"\n}", 4, "per-call is measured against each test's duration")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"junit\"\n  select-join \"|\"\n}", 4, "select-join joins the items of a select this tier does not declare")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"junit\"\n  select \"--filter\"\n}", 4, "select names no '{select}'")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"junit\"\n  named-only \"yes\"\n}", 4, "named-only takes no value")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"junit\"\n  query-cost 50\n}", 4, "query-cost takes no value: its lines are the runner's")]
    [InlineData("tier \"unit\" {\n  driver \"go\"\n  alone\n}", 3, "alone needs a value")]
    [InlineData("tier \"unit\" {\n  driver \"go\"\n  side-by-side \"\"\n}", 3, "side-by-side takes quoted non-empty strings only")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"junit\"\n  runner \"go\"\n}", 4, "runner and tests go together")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"junit\"\n  tests \"**/*_test.go\"\n}", 4, "runner and tests go together")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"junit\"\n  runner \"jest\"\n  tests \"**/*.js\"\n}", 4, "'jest' is not a runner testwalk knows; they are ")]
    [InlineData("tier \"unit\" {\n  run \"x\"\n  reports \"junit\"\n  select \"{select}\"\n  runner \"go\"\n  tests \"**/*_test.go\"\n}", 5, "has both `select` and `runner`")]
    [InlineData("tier \"unit\" {\n  driver \"go\"\n  tests \"**/*_test.go\"\n}", 3, "tests says how a selection reaches a tier's `run`")]
    [InlineData(Unit + Unit, 5, "tier 'unit' is declared twice (first on line 1)")]
    [InlineData("tier \"Unit Tests\" {\n  run \"x\"\n  reports \"junit\"\n}", 1, "a tier takes one name")]
    [InlineData("budget \"2m\"\n", 1, "the file declares no tier")]
    [InlineData("setup-budget \"5s\"\nserve \"app\" {\n  ready \"health\"\n}\n" + Unit, 3, "ready 'health' is not a path on the server")]
    [InlineData(Serve + Unit, 1, "serve needs a top-level setup-budget: the server's start is waited for within it")]
    [InlineData("setup-budget \"5s\"\nserve \"app\" {\n  ready \"/health\"\n  stop-grace \"5s\"\n}\n" + Unit, 2, "serve has no `ready-every`")]
    [InlineData("setup-budget \"5s\"\nserve \"app\" {\n  ready \"/health\"\n  ready-every \"50ms\"\n}\n" + Unit, 2, "serve has no `stop-grace`")]
    [InlineData("setup-budget \"5s\"\n" + Serve + Unit, 4, "ready-every 'soon' is not a duration")]
    [InlineData("postgres 18 {\n  migrate \"m\"\n}\n" + Unit, 1, "postgres takes its major version as one quoted number")]
    [InlineData("postgres \"18\" {\n  migrate \"m\"\n  schema \"s\"\n}\n" + Unit, 1, "postgres has no `app-role`")]
    [InlineData(Unit + "build \"unterminated\n", 5, "a quoted string does not span lines")]
    [InlineData(Unit + "module \"billing\" {\n  paths \"src/Billing/**\"\n  colour \"red\"\n}", 7, "'colour' is not a node module 'billing' takes")]
    [InlineData(Unit + "module \"billing\" {\n  paths\n}", 6, "paths needs a value")]
    [InlineData(Unit + "module \"billing\" {\n  paths \"src/Billing/**\"\n  models \"../x.kdl\"\n}", 7, "models '../x.kdl'")]
    [InlineData(Unit + "module {\n  paths \"src/**\"\n}", 5, "a module takes one name")]
    [InlineData(Unit + "module \"billing\" {\n  names \"Billing\"\n}", 5, "module 'billing' has no `paths`")]
    [InlineData(Unit + "module \"billing\" {\n  paths \"src/Billing/**\"\n  uses \"rates\"\n}", 7, "module 'billing' uses 'rates', which this file does not declare")]
    [InlineData(Unit + "module \"billing\" {\n  paths \"src/Billing/**\"\n  uses \"billing\"\n}", 7, "module 'billing' uses itself")]
    [InlineData(Unit + "module \"a\" {\n  paths \"a/**\"\n}\nmodule \"a\" {\n  paths \"b/**\"\n}", 8, "module 'a' is declared twice (first on line 5)")]
    [InlineData(Unit + "module \"a\" {\n  paths \"a/**\"\n  paths \"b/**\"\n}", 7, "paths is given twice (first on line 6)")]
    public void A_file_that_does_not_say_exactly_one_thing_is_refused_with_its_line(string text, int line, string fragment)
    {
        var refused = Assert.Throws<TestPlanRefusedException>(() => TestPlanFile.Read(text));

        Assert.Equal(line, refused.Line);
        Assert.StartsWith($"worktrack-test.kdl line {line}: ", refused.Message);
        Assert.Contains(fragment, refused.Message);
    }

    [GeneratedRegex("```kdl\n(.*?)```", RegexOptions.Singleline)]
    private static partial Regex KdlBlock();
}
