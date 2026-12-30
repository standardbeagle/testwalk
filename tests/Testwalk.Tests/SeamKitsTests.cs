using System.Diagnostics;
using Testwalk.Engine;
using Testwalk.Models;

namespace Testwalk.Tests;

/// <summary>
/// <c>init models --seams</c> for Node, Python, Rust and C++, judged by each language's own tools (Go's are in
/// <see cref="GoSeamsTests"/>): the tests a set brings pass; a program parks at an armed point when it is run with its
/// points, for a driver in another process and another language (this one, through the files of .NET's SeamDirectory);
/// a normal program passes the same armed point by; and the absence test fails when it should.
/// </summary>
[Trait("Tier", "Integration")]
public sealed class SeamKitsTests : IDisposable
{
    private const string Point = "shop.pay.read";

    private readonly DirectoryInfo _repo = Directory.CreateTempSubdirectory("testwalk-seams-");

    private string Folder => Path.Combine(_repo.FullName, "folder");

    public void Dispose() => _repo.Delete(recursive: true);

    private void Write(string path, string content)
    {
        var full = Path.Combine(_repo.FullName, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private Process Start(string[] command, bool driven = false)
    {
        var start = new ProcessStartInfo(command[0].StartsWith("./", StringComparison.Ordinal) ? Path.Combine(_repo.FullName, command[0][2..]) : command[0])
        {
            WorkingDirectory = _repo.FullName, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in command[1..]) start.ArgumentList.Add(arg);
        // The run this suite may be a part of has a test runner's variables, and a point must see only its own folder.
        start.Environment.Remove("NODE_TEST_CONTEXT");
        start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        if (driven) (start.Environment["STATEWALK_SEAMS_DIR"], start.Environment["STATEWALK_SEAMS_ACTOR"]) = (Folder, "a1");
        return Process.Start(start)!;
    }

    private static async Task<(int Exit, string Output)> End(Process process)
    {
        var (stdout, stderr) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout + await stderr);
    }

    private async Task<(int Exit, string Output)> Run(params string[] command)
    {
        using var process = Start(command);
        return await End(process);
    }

    private async Task<string> Passes(params string[] command)
    {
        var (exit, output) = await Run(command);
        Assert.True(exit == 0, $"{string.Join(' ', command)}\n{output}");
        return output;
    }

    private async Task Fails(string why, params string[] command)
    {
        var (exit, output) = await Run(command);
        Assert.True(exit != 0, output);
        Assert.Contains(why, output);
    }

    /// <summary>Both programs find the same armed point: the normal one leaves the arm and ends, the one with its points parks until it is let go.</summary>
    private async Task ParksOnlyWithItsPoints(string[] normal, string[] driven)
    {
        Directory.CreateDirectory(Folder);
        var arm = Path.Combine(Folder, $"a1.{Point}.arm");
        File.WriteAllText(arm, "");
        using (var process = Start(normal, driven: true))
        {
            var (exit, output) = await End(process);
            Assert.True(exit == 0, output);
            Assert.Equal(["read", "written"], output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()));
        }
        Assert.True(File.Exists(arm), "the normal program took the arm");

        using var parked = Start(driven, driven: true);
        try
        {
            var hit = Path.Combine(Folder, $"a1.{Point}.{parked.Id}.hit");
            for (var limit = DateTime.UtcNow.AddSeconds(30); !File.Exists(hit); await Task.Delay(5))
                Assert.True(DateTime.UtcNow < limit && !parked.HasExited, "it never parked");
            Assert.Equal("read", (await parked.StandardOutput.ReadLineAsync())?.Trim());
            var rest = parked.StandardOutput.ReadToEndAsync();
            await Task.Delay(100);
            Assert.False(parked.HasExited, "it went on by itself");
            File.WriteAllText(Path.ChangeExtension(hit, ".go"), "");
            await parked.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal((0, "written"), (parked.ExitCode, (await rest).Trim()));
            Assert.Empty(Directory.EnumerateFiles(Folder));
        }
        finally
        {
            if (!parked.HasExited) parked.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task Python()
    {
        ModelsInit.Init(_repo.FullName, ["python", "--seams"]).ToList();
        string[] tests = ["python3", "models/seams/test_statewalk_seams.py", "-v"];
        Assert.Contains("no pause point in the sources yet", await Passes(tests));
        Write("shop.py", $"def pay():\n    print('read', flush=True)\n    # seam: {Point}\n    print('written')\n");
        Write("app.py", "import shop\n\nshop.pay()\n");

        Assert.DoesNotContain("skipped", await Passes(tests));
        await ParksOnlyWithItsPoints(["python3", "app.py"], ["python3", "models/seams/statewalk_seams.py", "app.py"]);

        Write("shop.py", $"def pay():\n    print('read')  # seam: {Point}\n");
        await Fails("a pause point is a comment alone on its line", tests);
        Write("shop.py", $"import statewalk_seams\n\ndef pay():\n    statewalk_seams.at('{Point}')\n");
        await Fails("uses statewalk_seams itself", tests);
        Write("shop.py", $"def pay():\n    # seam: {Point}\n    print('{Point}')\n");
        await Fails($"a normal run holds '{Point}'", tests);
    }

    [Fact]
    public async Task Python_tasks_of_one_event_loop_are_driven_through_one_order()
    {
        ModelsInit.Init(_repo.FullName, ["python", "--seams"]).ToList();
        Write("shop.py", "stock = 1\n\nasync def take():\n    global stock\n    left = stock\n    # seam-async: shop.take.read\n    stock = left - 1\n");
        Write("models/driver/two.py", """
            import asyncio, os, sys
            sys.path[:0] = ["models/seams", os.getcwd()]
            import statewalk_seams as seams
            seams.install()
            import shop

            async def main():
                seams.arm("shop.take.read", 2)
                a = asyncio.create_task(shop.take())
                first = await seams.settle_async(a, 10)
                b = asyncio.create_task(shop.take())
                second = await seams.settle_async(b, 10)
                second.parked.release()
                print(first, second, await seams.settle_async(b, 10), await seams.settle_async(a, 0.05), shop.stock)
                seams.reset()
                print(await seams.settle_async(a, 10), shop.stock)

            asyncio.run(main())
            """);

        var output = await Passes("python3", "models/driver/two.py");

        // Both read 1, so both write 0: the lost update, every time.
        Assert.Equal("parked at shop.take.read parked at shop.take.read ended blocked 0\nended 0", output.Trim());
    }

    // A driver that fails between settle and release: the thread pool waits for the parked step as the program ends.
    [Fact]
    public async Task Python_ends_when_a_step_is_never_let_go()
    {
        ModelsInit.Init(_repo.FullName, ["python", "--seams"]).ToList();
        Write("models/driver/lost.py", """
            import concurrent.futures, sys
            sys.path[:0] = ["models/seams"]
            import statewalk_seams as seams
            seams.MAX_HELD = 0.3
            seams.arm("a.b")
            step = concurrent.futures.ThreadPoolExecutor().submit(seams.at, "a.b")
            print(seams.settle(step, 10))
            raise SystemExit(str(step.exception()))
            """);

        await Fails("parked at a.b and never let go", "python3", "models/driver/lost.py");
    }

    [Fact]
    public async Task Node()
    {
        ModelsInit.Init(_repo.FullName, ["ts", "--seams"]).ToList();
        string[] tests = ["node", "--test", "--test-reporter=tap", "models/seams/statewalk_seams.test.mjs"];
        Assert.Contains("no pause point in the sources yet", await Passes(tests));
        Write("package.json", "{ \"type\": \"module\" }\n");
        Write("shop.js", $"export async function pay() {{\n  console.log(\"read\")\n  // seam: {Point}\n  console.log(\"written\")\n}}\n");
        Write("app.js", "import { pay } from \"./shop.js\";\n\nawait pay();\n");

        Assert.DoesNotContain("# SKIP", await Passes(tests));
        string[] driven = ["node", "--import", "./models/seams/register.mjs", "app.js"];
        await ParksOnlyWithItsPoints(["node", "app.js"], driven);

        // A CommonJS module, and a function that is not async.
        Write("package.json", "{}\n");
        Write("app.js", $"function pay() {{\n  console.log(\"read\");\n  // seam-sync: {Point}\n  console.log(\"written\");\n}}\npay();\n");
        Write("shop.js", "");
        await ParksOnlyWithItsPoints(["node", "app.js"], driven);

        Write("shop.js", $"/* seam: {Point} */\n");
        await Fails("a pause point is a comment alone on its line", tests);
        Write("shop.js", $"globalThis[Symbol.for(\"statewalk.seams\")]?.at(\"{Point}\");\n");
        await Fails("uses statewalk_seams itself", tests);
    }

    [Fact]
    public async Task Rust()
    {
        ModelsInit.Init(_repo.FullName, ["rust", "--seams"]).ToList();
        Write("Cargo.toml", """
            [package]
            name = "shop"
            version = "0.1.0"
            edition = "2021"

            [dependencies]
            statewalk_seams = { path = "models/seams" }

            [features]
            statewalk = ["statewalk_seams/on"]
            """);
        Write("src/lib.rs", $"pub fn pay() {{\n    println!(\"read\");\n    statewalk_seams::seam!(\"{Point}\");\n    println!(\"written\");\n}}\n");
        Write("src/main.rs", "fn main() {\n    shop::pay();\n}\n");
        string[] cargo = ["cargo", "test", "--manifest-path", "models/seams/Cargo.toml"];

        Assert.Contains("3 passed", await Passes([.. cargo, "--features", "on", "--test", "parks"]));
        await Passes([.. cargo, "--test", "absence"]);
        await Passes("cargo", "build", "--target-dir", "normal");
        await Passes("cargo", "build", "--target-dir", "driven", "--features", "statewalk");
        await ParksOnlyWithItsPoints([Path.Combine(_repo.FullName, "normal/debug/shop")], [Path.Combine(_repo.FullName, "driven/debug/shop")]);

        // A point that no program reaches, and a name that a normal program holds.
        Write("src/lib.rs", $"pub fn pay() {{\n    println!(\"{Point}\");\n    statewalk_seams::seam!(\"{Point}\");\n}}\n\npub fn ship() {{\n    statewalk_seams::seam!(\"shop.ship.read\");\n}}\n");
        var (exit, output) = await Run([.. cargo, "--test", "absence"]);
        Assert.True(exit != 0, output);
        Assert.Contains($"built with [] holds \"{Point}\"", output);
        Assert.Contains("\"shop.ship.read\" is in no program built with", output);
    }

    [Fact]
    public async Task Cpp()
    {
        ModelsInit.Init(_repo.FullName, ["cpp", "--seams"]).ToList();
        // The project's own folder of models is no less its source than any other.
        Write("src/models/shop.cpp", $$"""
            #include "../../models/seams/statewalk_seams.hpp"
            #include <iostream>

            int main() {
                std::cout << "read" << std::endl;
                STATEWALK_SEAM(
                    "{{Point}}");
                std::cout << "written" << std::endl;
            }
            """);
        string[] compile = ["c++", "-std=c++17", "-Wall", "-Wextra", "-Werror", "-pthread"];
        await Task.WhenAll(
            Passes([.. compile, "models/seams/seams_test.cpp", "-o", "seams_test"]),
            Passes([.. compile, "models/seams/absence_test.cpp", "-o", "absence_test"]),
            Passes([.. compile, "-O2", "src/models/shop.cpp", "-o", "shop"]),
            Passes([.. compile, "-O2", "-DSTATEWALK_SEAMS", "src/models/shop.cpp", "-o", "shop_seams"]));

        Assert.Contains("3 passed", await Passes("./seams_test"));
        Assert.Contains("1 pause points, in no normal program", await Passes("./absence_test", ".", "--normal", "shop", "--driven", "shop_seams"));
        await ParksOnlyWithItsPoints([Path.Combine(_repo.FullName, "shop")], [Path.Combine(_repo.FullName, "shop_seams")]);

        await Fails($"holds \"{Point}\"", "./absence_test", ".", "--normal", "shop_seams", "--driven", "shop_seams");
        // The search for the machinery needs no point in the sources.
        Directory.CreateDirectory(Path.Combine(_repo.FullName, "none"));
        await Fails("holds \"STATEWALK_SEAMS_DIR\"", "./absence_test", "none", "--normal", "shop_seams", "--driven", "shop_seams");
        await Fails($"\"{Point}\" is in no driven program", "./absence_test", ".", "--normal", "shop", "--driven", "shop");
    }
}

/// <summary>What <c>--seams</c> writes for each stack, and what it says to those it writes none for.</summary>
[Trait("Tier", "Unit")]
public sealed class SeamKitFilesTests : IDisposable
{
    private readonly DirectoryInfo _repo = Directory.CreateTempSubdirectory("testwalk-seam-files-");

    public void Dispose() => _repo.Delete(recursive: true);

    [Theory]
    [InlineData("ts", "register.mjs,statewalk_seams.mjs,statewalk_seams.test.mjs", "// seam: a.dotted.name")]
    [InlineData("python", "statewalk_seams.py,test_statewalk_seams.py", "# seam: a.dotted.name")]
    [InlineData("rust", "Cargo.toml,absence.rs,lib.rs,parks.rs", "statewalk_seams::seam!(\"a.dotted.name\");")]
    [InlineData("cpp", "absence_test.cpp,seams_test.cpp,statewalk_seams.hpp", "STATEWALK_SEAM(\"a.dotted.name\");")]
    public void Pause_points_are_written_when_asked_for(string stack, string files, string how)
    {
        var folder = Path.Combine(_repo.FullName, "models/seams");
        Assert.Contains(ModelsInit.Init(_repo.FullName, [stack]), l => l.Contains($"testwalk init models {stack} --seams"));
        Assert.False(Directory.Exists(folder));

        Assert.Contains(ModelsInit.Init(_repo.FullName, [stack, "--seams"]), l => l.StartsWith("pause points: ", StringComparison.Ordinal) && l.Contains(how));

        Assert.Equal(files, string.Join(',', Directory.EnumerateFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal)));
    }

    [Theory]
    [InlineData("dotnet", "for .NET they are the package Statewalk.Seams")]
    [InlineData("kw", "the stack here is kw")]
    public void A_stack_without_them_is_told_which_have_them(string stack, string why)
    {
        var refused = Assert.Throws<AdapterInitRefusedException>(() => ModelsInit.Init(_repo.FullName, [stack, "--seams"]));

        Assert.Contains("ts, go, cpp, rust, python", refused.Message);
        Assert.Contains(why, refused.Message);
        Assert.Empty(_repo.EnumerateFileSystemInfos());
    }

    // Its driver is a Python script, but the code to stop is not Python.
    [Fact]
    public void A_project_in_a_language_without_them_gets_no_Python_ones()
    {
        File.WriteAllText(Path.Combine(_repo.FullName, "pom.xml"), "");

        var refused = Assert.Throws<AdapterInitRefusedException>(() => ModelsInit.Init(_repo.FullName, ["--seams"]));

        Assert.Contains("pom.xml", refused.Message);
        Assert.Single(_repo.EnumerateFileSystemInfos());
    }
}
