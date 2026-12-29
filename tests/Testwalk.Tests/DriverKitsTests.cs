using System.Diagnostics;
using System.Text.Json;
using Testwalk.Models;

namespace Testwalk.Tests;

/// <summary>
/// The driver kits <c>init models</c> writes beside a driver, one per language: each answers the same conversation the
/// same way, spoken to as statewalk does, and the samples and templates on a kit hold the kit as it is embedded.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class DriverKitsTests
{
    /// <summary>A driver on each kit: a product that only has a clock, and actions that end in each way a binding can.</summary>
    private const string Python = """
        from datetime import datetime, timezone
        from statewalk_io import Clock, done, ok, refused, serve, wait_until

        START = datetime(2026, 1, 1, 9, tzinfo=timezone.utc)
        clock = Clock(START)
        ready = iter(range(100))

        def reset(request):
            clock.set(START)
            return ok()

        def boom(request):
            raise ValueError("boom")

        actions = {
            "do": lambda r: done(ran=r["instance"]),
            "refuse": lambda r: refused("not_" + r["role"]),
            "boom": boom,
            "wait": lambda r: done(ran=str(wait_until("the third read", lambda: next(ready), lambda n: n >= 2))),
            "stall": lambda r: wait_until("the job to end", lambda: "running", lambda s: s == "ended", limit=0.05),
            "nothing": lambda r: None,
        }
        serve("kit", actions, lambda r: ok(clock.now().strftime("%Y-%m-%dT%H:%M:%SZ")), reset, advance=clock.advance)
        """;

    private const string Node = """
        import { Clock, done, ok, refused, serve, waitUntil } from "./statewalk_io.mjs";

        const START = Date.UTC(2026, 0, 1, 9);
        const clock = new Clock(START);
        let reads = 0;
        const actions = {
          do: (r) => done({ ran: r.instance }),
          refuse: async (r) => refused("not_" + r.role),
          boom: () => { throw new Error("boom"); },
          wait: async () => done({ ran: String(await waitUntil("the third read", () => reads++, (n) => n >= 2)) }),
          stall: () => waitUntil("the job to end", async () => "running", (s) => s === "ended", 50),
          nothing: () => undefined,
        };
        await serve({
          name: "kit", actions, advance: clock.advance,
          observe: () => ok(new Date(clock.now()).toISOString().slice(0, 19) + "Z"),
          reset: () => { clock.set(START); return ok(); },
        });
        """;

    private const string Go = """
        package main

        import (
        	"strconv"
        	"time"
        )

        func main() {
        	var clock Clock
        	reads := -1
        	Serve(Driver{
        		Name: "kit",
        		Actions: map[string]func(Request) Reply{
        			"do":     func(r Request) Reply { return Reply{Result: "done", Fields: map[string]any{"ran": r.Instance}} },
        			"refuse": func(r Request) Reply { return Refused("not_" + r.Role) },
        			"boom":   func(Request) Reply { panic("boom") },
        			"wait": func(Request) Reply {
        				n, _ := WaitUntil("the third read", time.Second, func() int { reads++; return reads }, func(n int) bool { return n >= 2 })
        				return Reply{Result: "done", Fields: map[string]any{"ran": strconv.Itoa(n)}}
        			},
        			"stall": func(Request) Reply {
        				_, err := WaitUntil("the job to end", 50*time.Millisecond, func() string { return "running" }, func(s string) bool { return s == "ended" })
        				return Fault(err)
        			},
        			"nothing": func(Request) Reply { return Reply{} },
        		},
        		Observe: func(Request) Reply { return State(clock.Now().Format(time.RFC3339)) },
        		Reset:   func(Request) Reply { clock.Set(time.Date(2026, 1, 1, 9, 0, 0, 0, time.UTC)); return Ok() },
        		Advance: clock.Advance,
        	})
        }
        """;

    /// <summary>What statewalk sends, and what must be in the reply: its result, then parts of its text.</summary>
    private static readonly (string Request, string Result, string[] Holds)[] Conversation =
    [
        ("\"op\":\"hello\",\"protocol\":1", "ok", ["\"driver\":\"kit\"", "\"adapters\":[\"api\"]", "\"capabilities\":[\"clock\"]"]),
        ("\"op\":\"hello\",\"protocol\":2", "fault", ["speaks protocol 1, not 2"]),
        ("\"op\":\"reset\",\"fixture\":\"empty\"", "ok", []),
        ("\"op\":\"observe\",\"machine\":\"M\",\"instance\":\"a\"", "ok", ["\"state\":\"2026-01-01T09:00:00Z\""]),
        ("\"op\":\"advance\",\"machine\":\"M\",\"action\":\"expire\",\"clockBy\":\"PT31S\"", "done", []),
        ("\"op\":\"observe\",\"machine\":\"M\",\"instance\":\"a\"", "ok", ["\"state\":\"2026-01-01T09:00:31Z\""]),
        ("\"op\":\"advance\",\"machine\":\"M\",\"action\":\"expire\",\"clockBy\":\"P1W2DT3H4M5.0S\"", "done", []),
        ("\"op\":\"observe\",\"machine\":\"M\",\"instance\":\"a\"", "ok", ["\"state\":\"2026-01-10T12:04:36Z\""]),
        ("\"op\":\"advance\",\"machine\":\"M\",\"action\":\"expire\",\"clockBy\":\"P1M\"", "fault", ["not a duration", "P1M"]),
        ("\"op\":\"advance\",\"machine\":\"M\",\"action\":\"expire\",\"clockBy\":\"PT\"", "fault", ["not a duration"]),
        ("\"op\":\"advance\",\"machine\":\"M\",\"action\":\"expire\",\"clockTo\":\"deadline\"", "unsupported", ["clock to deadline"]),
        ("\"op\":\"reset\",\"fixture\":\"empty\"", "ok", []),
        ("\"op\":\"observe\",\"machine\":\"M\",\"instance\":\"a\"", "ok", ["\"state\":\"2026-01-01T09:00:00Z\""]),
        ("\"op\":\"perform\",\"machine\":\"M\",\"action\":\"do\",\"instance\":\"\u00e9\"", "done", []),
        ("\"op\":\"perform\",\"machine\":\"M\",\"action\":\"refuse\",\"instance\":\"a\",\"role\":\"owner\"", "refused", ["\"code\":\"not_owner\""]),
        ("\"op\":\"perform\",\"machine\":\"M\",\"action\":\"boom\",\"instance\":\"a\"", "fault", ["boom"]),
        ("\"op\":\"perform\",\"machine\":\"M\",\"action\":\"wait\",\"instance\":\"a\"", "done", ["\"ran\":\"2\""]),
        ("\"op\":\"perform\",\"machine\":\"M\",\"action\":\"stall\",\"instance\":\"a\"", "fault", ["waited", "for the job to end; last seen: ", "running"]),
        ("\"op\":\"perform\",\"machine\":\"M\",\"action\":\"nothing\",\"instance\":\"a\"", "fault", ["which is not a reply"]),
        ("\"op\":\"perform\",\"machine\":\"M\",\"action\":\"other\",\"instance\":\"a\"", "unsupported", ["M.other is not bound yet: bind it to the product's public surface"]),
        ("\"op\":\"dance\"", "fault", ["unknown op dance"]),
        ("\"op\":\"bye\"", "ok", []),
    ];

    [Theory]
    [InlineData("python", "driver.py", Python, "python3 models/driver/driver.py")]
    [InlineData("ts", "driver.mjs", Node, "node models/driver/driver.mjs")]
    [InlineData("go", "main.go", Go, "go run ./models/driver")]
    public async Task Each_kit_answers_statewalk_the_same_way(string stack, string file, string driver, string command)
    {
        var repo = Directory.CreateTempSubdirectory("testwalk-kit-");
        try
        {
            if (stack == "go") File.WriteAllText(Path.Combine(repo.FullName, "go.mod"), "module example.com/shop\n\ngo 1.18\n");
            _ = ModelsInit.Init(repo.FullName, [stack], docker: false).ToList();
            File.WriteAllText(Path.Combine(repo.FullName, "models/driver", file), driver);

            var words = command.Split(' ');
            var start = new ProcessStartInfo(words[0], words[1..]) { WorkingDirectory = repo.FullName, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var process = Process.Start(start)!;
            var (stdout, stderr) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
            // A blank line and one that is no request come first, and a request after bye that nothing may answer comes last.
            var lines = Conversation.Select((c, i) => $"{{\"id\":{i + 1},{c.Request}}}").Prepend("not json").Prepend("").Append("{\"id\":99,\"op\":\"reset\"}");
            try { await process.StandardInput.WriteAsync(string.Join('\n', lines) + "\n"); process.StandardInput.Close(); }
            catch (IOException) { } // it has left after bye, or it never started: its replies and stderr say which
            await process.WaitForExitAsync();

            var said = $"{await stdout}\n{await stderr}";
            Assert.True(process.ExitCode == 0, said);
            var replies = (await stdout).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.True(replies.Length == Conversation.Length + 1, said);
            Assert.Equal("fault", JsonDocument.Parse(replies[0]).RootElement.GetProperty("result").GetString());
            foreach (var (expected, i) in Conversation.Select((c, i) => (c, i)))
            {
                var reply = JsonDocument.Parse(replies[i + 1]).RootElement;
                Assert.True(reply.GetProperty("id").GetInt32() == i + 1 && reply.GetProperty("result").GetString() == expected.Result,
                    $"to {expected.Request} the kit answered {replies[i + 1]}");
                var text = JsonSerializer.Serialize(reply, Plain);
                Assert.All(expected.Holds, part => Assert.Contains(part, text));
                if (expected.Request.Contains("\"do\"")) Assert.Equal("\u00e9", reply.GetProperty("fields").GetProperty("ran").GetString());
            }
        }
        finally { repo.Delete(recursive: true); }
    }

    private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The bindings of the starter model in Node, against a product that is a map: the whole way through statewalk.</summary>
    [Fact]
    public async Task A_bound_node_driver_passes_every_scenario_of_the_starter_model()
    {
        using var sample = new SampleGround("models");
        File.Delete(Path.Combine(sample.Repo, "testwalk.kdl"));
        _ = ModelsInit.Init(sample.Repo, ["ts", "--name", "order"], docker: false).ToList();
        sample.Write("models/driver/driver.mjs", """
            import { done, ok, refused, serve } from "./statewalk_io.mjs";

            const MOVES = { "None create": "Draft", "Draft publish": "Active", "Active unpublish": "Draft", "Draft archive": "Archived", "Active archive": "Archived" };
            const orders = new Map();
            const state = (r) => orders.get(r.instance) ?? "None";
            const act = (r) => {
              const to = r.role === "owner" ? MOVES[`${state(r)} ${r.action}`] : undefined;
              if (!to) return refused("no");
              orders.set(r.instance, to);
              return done();
            };
            await serve({
              name: "order", actions: { create: act, publish: act, unpublish: act, archive: act },
              observe: (r) => ok(state(r)), reset: () => { orders.clear(); return ok(); },
            });
            """);

        var run = await sample.RunAsync([]);

        Assert.True(run.Exit == 0, run.ToString());
        Assert.Contains(run.Lines, l => l.Contains("statewalk run models/order.kdl: 88 passed, 0 failed, 0 not checked"));
    }

    [Theory]
    [InlineData("python", "samples/members/statewalk_io.py")]
    [InlineData("go", "samples/jobqueue/models/driver/statewalk_io.go")]
    [InlineData("go", "templates/go/models/driver/statewalk_io.go")]
    public void A_sample_or_template_on_a_kit_holds_the_kit_as_it_is_embedded(string stack, string copy)
    {
        var kit = Templates.Embedded(stack, "kit").Single();
        Assert.Equal(kit.Content, File.ReadAllText(RepoFiles.FullPath(copy)));
    }

    [Fact]
    public void A_driver_written_before_the_kit_is_kept_and_gets_no_kit_beside_it()
    {
        var repo = Directory.CreateTempSubdirectory("testwalk-kit-");
        try
        {
            Directory.CreateDirectory(Path.Combine(repo.FullName, "models/driver"));
            File.WriteAllText(Path.Combine(repo.FullName, "models/driver/main.go"), "package main\n\ntype Request struct{}\n");

            var lines = ModelsInit.Init(repo.FullName, ["go"]).ToList();

            Assert.Contains("kept models/driver/main.go, which exists", lines);
            Assert.False(File.Exists(Path.Combine(repo.FullName, "models/driver/statewalk_io.go")), "its names could clash with the driver's");
        }
        finally { repo.Delete(recursive: true); }
    }
}
