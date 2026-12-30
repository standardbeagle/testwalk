using System.Collections.Immutable;

namespace Testwalk.Models;

/// <summary>What <see cref="ModelsInit"/> writes: the starter model, its README, a driver per stack and the tier lines.</summary>
internal static class Templates
{
    public static string Model(string name, string machine) => $$"""
        // A starter lifecycle model. Rename it for an entity of yours whose status a person can see and act on,
        // and make each state and action cite the spec rule it carries (R1, R2, ...).
        //   statewalk check models/{{name}}.kdl     # sound? (invariants, deadlocks, moves nothing reaches)
        //   statewalk tlc models/{{name}}.kdl       # TLC's second opinion, in a container
        //   statewalk gen models/{{name}}.kdl --out models/features
        model "{{name}}"
        fixture "empty"                         // the product state the driver's reset brings back

        actor "olga" role="owner"
        actor "vic" role="viewer"

        machine "{{machine}}" {
            state "None" unborn=#true description="not created yet"
            state "Draft" initial=#true description="R1: a new {{name}} is a draft only its owner sees"
            state "Active" description="R2: an active {{name}} is visible to viewers"
            state "Archived" terminal=#true description="R3: an archived {{name}} is read-only for good"

            instance "a" initial="None"
            instance "b" initial="None"

            action "create" creates=#true description="R1" {
                move from="None" to="Draft"
                roles "owner"
            }
            action "publish" description="R2" {
                move from="Draft" to="Active"
                roles "owner"
            }
            action "unpublish" description="R2" {
                move from="Active" to="Draft"
                roles "owner"
            }
            action "archive" description="R3" {
                move from="Draft" to="Archived"
                move from="Active" to="Archived"
                roles "owner"
            }
        }

        invariant "archived-is-bounded" "count({{machine}}, Archived) <= 2"

        """;

    public static string Readme(string name) => $$"""
        # Models

        Each file here is a lifecycle model: the states of one entity a person can see, the actions between them,
        who may take each and the rules that always hold. They are checked on every run and every commit, so a
        rule that cannot hold is found while it is still a spec question, not in review.

        | check | when | what it proves |
        |---|---|---|
        | `statewalk check models/{{name}}.kdl` | on save, pre-commit (`testwalk fast`) | the model is sound: invariants hold, no deadlock, every move reachable |
        | `statewalk tlc models/{{name}}.kdl` | pre-commit, CI | TLC agrees, independently |
        | `statewalk run ... --driver` | CI, against the running product (`testwalk`) | the product does what the model says, every transition, pair and refusal |

        The driver in `driver/` binds each action to the product's **public** surface (its routes, commands or
        controls), never to its internals: a binding that reads the table the action just wrote passes everything.
        An action not bound yet answers `unsupported`, which statewalk reports as not checked, never as passed. Until the
        driver reaches the product the tier fails: a model that is only checked tests nothing of the application.
        A model that thinks a design through, with nothing to drive, says so: `model "idea" kind="concept"`.

        Hand-written TLA+ for a concurrent protocol goes in `tla/` and runs as `tlc "models/tla/Protocol.tla"` in
        the models tier.

        """;

    public static string Tiers(string name, string driver, bool docker) => $$"""
        // The model checked, and your product driven through its scenarios, on every run; `testwalk fast` checks it on each commit that reaches it.
        // The tier fails until the driver reaches your product: a model that drives nothing tests nothing of it.
        // When the product takes long to start, move the gen and run lines to a tier of their own with `named-only`, and run that tier in CI.
        tier "models" {
          statewalk "check" "models/{{name}}.kdl"
          {{(docker ? "" : "// TLC, a second opinion on the same states; it needs docker: ")}}statewalk "tlc" "models/{{name}}.kdl"
          statewalk "gen" "models/{{name}}.kdl" "--out" "{batch.dir}/features"
          statewalk "run" "models/{{name}}.kdl" "{batch.dir}/features" "--driver" "{{driver}}"
        }

        """;

    public static string KwTiers(string app) => $$"""
        // The app's statechart: kw check validates it, kw verify proves its claims with TLC over every reachable state.
        // A claim is a rule over every state ((claim name :on Entity :assert expr)) or every step ((old field) reads before it).
        tier "models" {
          kw "check" "{{app}}"
          kw "verify" "{{app}}"
        }

        // At land: what the edit changes against the last built manifest (the deploy window, exposure, authorization).
        tier "models-land" {
          named-only
          kw "diff" "{{app}}" "--against" "gen/runtime/manifest.json" "--fail-on" "destructive-gated"
        }

        """;

    public static (ImmutableArray<(string Path, string Content)> Files, string Command) Driver(string stack, string name, string machine) => stack switch
    {
        "dotnet" => ([("models/driver/ModelsDriver.csproj", DotnetProject), ("models/driver/Program.cs", DotnetProgram(name, machine))],
            "dotnet run --project models/driver"),
        "ts" => ([("models/driver/driver.mjs", Node(name))], "node models/driver/driver.mjs"),
        "go" => ([("models/driver/main.go", Go(name))], "go run ./models/driver"),
        "rust" => ([("models/driver/Cargo.toml", RustManifest), ("models/driver/src/main.rs", Rust(name, machine))],
            "cargo run -q --manifest-path models/driver/Cargo.toml"),
        _ => ([("models/driver/driver.py", Python(name))], "python3 models/driver/driver.py"),
    };

    /// <summary>The files this assembly holds for a stack, by what they are: their folder under Models, and the one they are written into.</summary>
    private static readonly ImmutableDictionary<(string Stack, string What), (string Folder, string Into)> EmbeddedFiles =
        new Dictionary<(string, string), (string, string)>
        {
            [("go", "seams")] = ("GoSeams", "internal/seams"),
            [("ts", "seams")] = ("NodeSeams", "models/seams"),
            [("python", "seams")] = ("PythonSeams", "models/seams"),
            [("rust", "seams")] = ("RustSeams", "models/seams"),
            [("cpp", "seams")] = ("CppSeams", "models/seams"),
            [("go", "kit")] = ("DriverKits/go", "models/driver"),
            [("ts", "kit")] = ("DriverKits/ts", "models/driver"),
            [("python", "kit")] = ("DriverKits/python", "models/driver"),
            [("cpp", "kit")] = ("DriverKits/python", "models/driver"),
        }.ToImmutableDictionary();

    /// <summary>The stacks <c>--seams</c> writes pause points for.</summary>
    public static IEnumerable<string> SeamStacks => ModelsInit.Stacks.Where(s => Embeds(s, "seams"));

    /// <summary>How a pause point is written in a stack with them, where a driver learns to arm it, and what shows that a normal build holds none.</summary>
    public static string SeamsNext(string stack) => stack switch
    {
        "go" => "write `if seams.Enabled { seams.At(\"a.dotted.name\") }` between two steps that can race; internal/seams/seams.go says how a driver arms them, "
            + "and internal/seams/absence_test.go fails when a normal build holds one (put your release's build flags there)",
        "ts" => "write the comment `// seam: a.dotted.name` on a line of its own between two steps that can race; models/seams/statewalk_seams.mjs says how a driver arms them, "
            + "and `node --test models/seams/statewalk_seams.test.mjs` fails when a normal run holds one (name your release's folder there, if you build one)",
        "python" => "write the comment `# seam: a.dotted.name` on a line of its own between two steps that can race; models/seams/statewalk_seams.py says how a driver arms them, "
            + "and `python3 models/seams/test_statewalk_seams.py` fails when a normal run holds one",
        "rust" => "add the crate models/seams and a feature `statewalk` to your Cargo.toml as models/seams/lib.rs says, and write `statewalk_seams::seam!(\"a.dotted.name\");` between two steps that can race; "
            + "`cargo test --manifest-path models/seams/Cargo.toml --test absence` fails when a normal build holds one (put your release's build flags in absence.rs)",
        "cpp" => "write `STATEWALK_SEAM(\"a.dotted.name\");` between two steps that can race; models/seams/statewalk_seams.hpp has the lines for your CMakeLists.txt and says how a driver arms them, "
            + "and models/seams/absence_test.cpp fails when a normal program holds one",
        _ => throw new ArgumentOutOfRangeException(nameof(stack), stack, "a stack with no pause points"),
    };

    public static bool Embeds(string stack, string what) => EmbeddedFiles.ContainsKey((stack, what));

    /// <summary>The embedded files of a stack, as they are written into the repository; none when it has no such set.</summary>
    public static IEnumerable<(string Path, string Content)> Embedded(string stack, string what)
    {
        if (!EmbeddedFiles.TryGetValue((stack, what), out var set)) yield break;
        var prefix = $"Testwalk.Models.{set.Folder}/";
        var assembly = typeof(Templates).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            yield return ($"{set.Into}/{name[prefix.Length..]}", reader.ReadToEnd());
        }
    }

    private const string Bind = "bind it to the product's public surface";

    private const string DotnetProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <!-- The statewalk driver for models/*.kdl. Statewalk.DriverKit comes from nuget.org. -->
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>net10.0</TargetFramework>
            <Nullable>enable</Nullable>
            <ImplicitUsings>enable</ImplicitUsings>
            <IsPackable>false</IsPackable>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="Statewalk.DriverKit" Version="1.1.0" />
          </ItemGroup>
        </Project>

        """;

    private static string DotnetProgram(string name, string machine) => $$$"""
        using Statewalk.Driver;

        // The statewalk driver for models/{{{name}}}.kdl. Each binding goes through the product's public surface (a
        // route, a command, a control's accessible name) and cites the rule it rests on. Until reset is bound every
        // scenario is reported not checked, never passed.
        return await DriverHost.RunAsync(new {{{machine}}}Driver());

        sealed class {{{machine}}}Driver : IDriverHandler
        {
            private readonly Dictionary<string, string> _ids = new(); // model instance -> the product's id for it

            public Reply Hello(Request request) => new() { Result = "ok", Driver = "{{{name}}}", Adapters = ["api"] };

            // Bring the product to the model's fixture ("empty"): a fresh database, a reset route, a restarted process.
            public Task<Reply> ResetAsync(Request request, CancellationToken ct)
            {
                _ids.Clear();
                return Task.FromResult(DriverHost.Unsupported("reset is not bound yet: {{{Bind}}}"));
            }

            // Answer Done(), Refused(code) with the product's refusal code, or Unsupported(why) for a role with no route.
            public Task<Reply> PerformAsync(Request r, CancellationToken ct) => Task.FromResult(r.Action switch
            {
                // "create" => ...POST /{{{name}}}s as r.Actor, remember the id in _ids[r.Instance!]...
                _ => DriverHost.Unsupported($"{r.Machine}.{r.Action} is not bound yet: {{{Bind}}}"),
            });

            // Read the instance's state the way a person or a caller tells it apart (the contract's observable state).
            public Task<Reply> ObserveAsync(Request r, CancellationToken ct) =>
                Task.FromResult(_ids.ContainsKey(r.Instance!) ? DriverHost.Unsupported("observe is not bound yet") : DriverHost.Ok("None"));

            public Task ShutdownAsync() => Task.CompletedTask;
        }

        """;

    private static string Node(string name) => $$$"""
        // The statewalk driver for models/{{{name}}}.kdl. Each binding goes through the product's public surface (a route, a
        // control's accessible name) and cites the rule it rests on. Until reset is bound every scenario is reported not
        // checked, never passed. statewalk_io.mjs speaks to statewalk; it also has waitUntil, and a Clock to serve with
        // `advance: clock.advance` when a model's `clock` moves the product's time.
        import { done, ok, refused, serve, unsupported } from "./statewalk_io.mjs";

        const ids = new Map(); // model instance -> the product's id for it

        // One function per action: return done(), refused(the product's code), or unsupported(why) for a role with no route.
        const actions = {
          // create: async (request) => { /* POST /{{{name}}}s as request.actor, then ids.set(request.instance, ...) */ return done(); },
        };

        // Read the instance's state the way a person or a caller tells it apart, and return ok(state).
        const observe = (request) => (ids.has(request.instance) ? unsupported("observe is not bound yet") : ok("None"));

        // Bring the product to the model's fixture ("empty"): a fresh database, a reset route, a restarted process. Then return ok().
        function reset(request) {
          ids.clear();
          return unsupported("reset is not bound yet: {{{Bind}}}");
        }

        await serve({ name: "{{{name}}}", actions, observe, reset });

        """;

    private static string Go(string name) => $$$"""
        // The statewalk driver for models/{{{name}}}.kdl. Each binding goes through the product's public surface (a route, a
        // command) and cites the rule it rests on. Until reset is bound every scenario is reported not checked, never
        // passed. statewalk_io.go speaks to statewalk; it also has WaitUntil, and a Clock to serve with
        // Advance: clock.Advance when a model's `clock` moves the product's time.
        package main

        var ids = map[string]string{} // model instance -> the product's id for it

        // One function per action: return Done(), Refused(the product's code), or Unsupported(why) for a role with no route.
        var actions = map[string]func(Request) Reply{
        	// "create": func(r Request) Reply { /* POST /{{{name}}}s as r.Actor, then ids[r.Instance] = ... */ return Done() },
        }

        // observe reads the instance's state the way a person or a caller tells it apart, and returns State(name).
        func observe(r Request) Reply {
        	if _, ok := ids[r.Instance]; ok {
        		return Unsupported("observe is not bound yet")
        	}
        	return State("None")
        }

        // reset brings the product to the model's fixture ("empty"): a fresh database, a reset route, a restarted process. Then it returns Ok().
        func reset(r Request) Reply {
        	ids = map[string]string{}
        	return Unsupported("reset is not bound yet: {{{Bind}}}")
        }

        func main() {
        	Serve(Driver{Name: "{{{name}}}", Actions: actions, Observe: observe, Reset: reset})
        }

        """;

    private const string RustManifest = """
        # The statewalk driver for models/*.kdl, its own workspace so the project's does not have to list it.
        [package]
        name = "models-driver"
        version = "0.0.0"
        edition = "2021"
        publish = false

        [dependencies]
        serde_json = "1"

        [workspace]

        """;

    private static string Rust(string name, string machine) => $$$"""
        //! The statewalk driver for models/{{{name}}}.kdl: JSON lines on stdin and stdout. Each binding goes through the
        //! product's public surface (a route, a command) and cites the rule it rests on. Until reset is bound every
        //! scenario is reported not checked, never passed. Logs go to stderr: stdout is the protocol.
        use serde_json::{json, Value};
        use std::collections::HashMap;
        use std::io::{self, BufRead, Write};

        fn unsupported(message: String) -> Value {
            json!({ "result": "unsupported", "message": message })
        }

        fn main() {
            // model instance -> the product's id for it
            let mut ids: HashMap<String, String> = HashMap::new();
            let stdout = io::stdout();
            for line in io::stdin().lock().lines() {
                let Ok(line) = line else { break };
                if line.trim().is_empty() { continue; }
                let Ok(req) = serde_json::from_str::<Value>(&line) else { continue };
                let op = req["op"].as_str().unwrap_or_default();
                let action = req["action"].as_str().unwrap_or_default();
                let instance = req["instance"].as_str().unwrap_or_default();
                let mut reply = match op {
                    "hello" => json!({ "result": "ok", "driver": "{{{name}}}", "adapters": ["api"] }),
                    "reset" => { ids.clear(); unsupported("reset is not bound yet: {{{Bind}}}".into()) }
                    // One arm per action: json!({"result": "done"}), a refusal with the product's code, or unsupported.
                    "perform" => match action {
                        // "create" => { /* POST /{{{name}}}s */ json!({ "result": "done" }) }
                        _ => unsupported(format!("{{{machine}}}.{action} is not bound yet: {{{Bind}}}")),
                    },
                    "observe" if ids.contains_key(instance) => unsupported("observe is not bound yet".into()),
                    "observe" => json!({ "result": "ok", "state": "None", "fields": {} }),
                    "bye" => json!({ "result": "ok" }),
                    other => unsupported(other.to_string()),
                };
                reply["id"] = req["id"].clone();
                let mut out = stdout.lock();
                let _ = writeln!(out, "{reply}");
                let _ = out.flush();
                if op == "bye" { break; }
            }
        }

        """;

    private static string Python(string name) => $$$""""
        # The statewalk driver for models/{{{name}}}.kdl. Each binding drives the product through its public surface (its CLI,
        # its socket, its routes) and cites the rule it rests on. Until reset is bound every scenario is reported not
        # checked, never passed. statewalk_io.py speaks to statewalk; it also has wait_until, and a Clock to serve with
        # advance=clock.advance when a model's `clock` moves the product's time.
        from statewalk_io import done, ok, refused, serve, unsupported

        ids = {}  # model instance -> the product's id for it

        # One function per action, which takes the request: return done(), refused(the product's code), or unsupported(why)
        # for a role with no route.
        # def create(request): ...run the product's command as request["actor"], then ids[request["instance"]] = ...

        ACTIONS = {
            # "create": create,
        }

        def observe(request):
            """Read the instance's state the way a person or a caller tells it apart, and return ok(state)."""
            if request["instance"] in ids:
                return unsupported("observe is not bound yet")
            return ok("None")

        def reset(request):
            """Bring the product to the model's fixture ("empty"): a fresh database, a reset route, a restarted process. Then return ok()."""
            ids.clear()
            return unsupported("reset is not bound yet: {{{Bind}}}")

        serve("{{{name}}}", ACTIONS, observe, reset)

        """";
}
