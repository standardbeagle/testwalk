using System.Collections.Immutable;
using Testwalk.Drivers.Builtin;
using Testwalk.Reports;

namespace Testwalk.Tests;

/// <summary>What <see cref="RaceReports"/> reads from reports as go 1.26 and clang's and gcc's ThreadSanitizer printed them (some library frames left out).</summary>
[Trait("Tier", "Unit")]
public sealed class RaceReportsTests
{
    /// <summary>A race inside <c>TestPar1</c>, as a run of parallel tests prints it: under <c>TestPar2</c>, which passed.</summary>
    public const string GoInATest = """
        === CONT  TestPar2
        --- PASS: TestPar2 (0.00s)
        ==================
        WARNING: DATA RACE
        Read at 0x00c0000182e8 by goroutine 15:
          example.com/r/a.Bump.func1()
              /home/dev/r/a/a.go:5 +0x35

        Previous write at 0x00c0000182e8 by goroutine 13:
          example.com/r/a.Bump()
              /home/dev/r/a/a.go:6 +0xfa
          example.com/r/a.TestPar1()
              /home/dev/r/a/a_test.go:8 +0x4d
          testing.tRunner()
              /usr/local/go/src/testing/testing.go:2036 +0x21c

        Goroutine 15 (running) created at:
          example.com/r/a.Bump()
              /home/dev/r/a/a.go:5 +0xdc
          example.com/r/a.TestPar1()
              /home/dev/r/a/a_test.go:8 +0x4d
        ==================
            testing.go:1712: race detected during execution of test
        --- FAIL: TestPar1 (0.00s)
        """;

    /// <summary>A race in a map, outside any test: the runtime's frame comes first on both sides.</summary>
    public const string GoOutside = """
        PASS
        ==================
        WARNING: DATA RACE
        Write at 0x00c000116000 by goroutine 6:
          runtime.mapassign_faststr()
              /usr/local/go/src/internal/runtime/maps/runtime_faststr.go:263 +0x0
          main.main.func1()
              /home/dev/r/c/c.go:6 +0x46

        Previous write at 0x00c000116000 by main goroutine:
          runtime.mapassign_faststr()
              /usr/local/go/src/internal/runtime/maps/runtime_faststr.go:263 +0x0
          main.main()
              /home/dev/r/c/c.go:7 +0x104

        Goroutine 6 (running) created at:
          main.main()
              /home/dev/r/c/c.go:6 +0xe4
        ==================
        Found 1 data race(s)
        FAIL	example.com/r/c	1.032s
        """;

    public const string Tsan = """
        ==================
        WARNING: ThreadSanitizer: data race (pid=3472878)
          Write of size 4 at 0x5555569ee758 by thread T2:
            #0 std::__atomic_base<int>::store(int, std::memory_order) /usr/include/c++/15/bits/atomic_base.h:481:2 (t+0xebe70) (BuildId: 36dbef3d)
            #1 CalcTest_Races_Test::TestBody()::'lambda'()::operator()() const /home/dev/t/t.cpp:4:62 (t+0xebe74) (BuildId: 36dbef3d)
            #2 <null> <null> (libstdc++.so.6+0xf5ef8) (BuildId: 6e43dbb0)

          Previous write of size 4 at 0x5555569ee758 by thread T1 (mutexes: write M0):
            #0 bump(int*) /home/dev/t/bump.cpp:9 (t+0xebe74) (BuildId: 36dbef3d)
            #1 <null> <null> (libstdc++.so.6+0xf5ef8) (BuildId: 6e43dbb0)

          Location is global 'n' of size 4 at 0x5555569ee758 (t+0x149a758)

          Thread T2 (tid=3472881, running) created by main thread at:
            #0 pthread_create ../../../../src/libsanitizer/tsan/tsan_interceptors_posix.cpp:1078 (libtsan.so.2+0x5cb02) (BuildId: 2166df8c)
            #1 CalcTest_Races_Test::TestBody() /home/dev/t/t.cpp:4:90 (t+0xeb6a8) (BuildId: 36dbef3d)

        SUMMARY: ThreadSanitizer: data race /home/dev/t/t.cpp:4:62 in CalcTest_Races_Test::TestBody()::'lambda'()::operator()() const
        ==================
        ThreadSanitizer: reported 1 warnings
        """;

    private const string TsanLockOrder = """
        ==================
        WARNING: ThreadSanitizer: lock-order-inversion (potential deadlock) (pid=3718798)
          Cycle in lock order graph: M0 (0x5555569ee758) => M1 (0x5555569ee780) => M0

          Mutex M1 acquired here while holding mutex M0 in thread T1:
            #0 pthread_mutex_lock <null> (l+0x6734b) (BuildId: 47973246)
            #1 std::mutex::lock() /usr/lib/gcc/x86_64-linux-gnu/15/../../../../include/c++/15/bits/std_mutex.h:115:17 (l+0xec6f7)
            #2 main::$_0::operator()() const /home/dev/t/l.cpp:4:68 (l+0xebd0e) (BuildId: 47973246)

        SUMMARY: ThreadSanitizer: lock-order-inversion (potential deadlock) (/home/dev/t/l+0x6734b) (BuildId: 47973246) in pthread_mutex_lock
        ==================
        """;

    [Fact]
    public void A_go_race_is_named_by_its_places_and_names_the_test_in_its_stacks()
    {
        var race = Assert.Single(RaceReports.Read(GoInATest));

        Assert.Equal("data race at a.go:5 and a.go:6", race.Name);
        Assert.Equal("data race: read at a.go:5 in example.com/r/a.Bump.func1, write at a.go:6 in example.com/r/a.Bump", race.Message);
        Assert.StartsWith("WARNING: DATA RACE\nRead at", race.Report);
        Assert.EndsWith("a_test.go:8 +0x4d", race.Report);
        Assert.Contains("example.com/r/a.TestPar1", race.Functions);
        Assert.DoesNotContain(race.Functions, f => f.Contains("TestPar2"));
    }

    [Fact]
    public void A_race_in_a_map_is_its_callers()
    {
        Assert.Equal("data race: write at c.go:6 in main.main.func1, write at c.go:7 in main.main", Assert.Single(RaceReports.Read(GoOutside)).Message);
    }

    [Fact]
    public void A_ThreadSanitizer_race_is_named_the_same_way()
    {
        var race = Assert.Single(RaceReports.Read(Tsan));

        Assert.Equal("data race at bump.cpp:9 and t.cpp:4", race.Name);
        Assert.Contains("write at bump.cpp:9 in bump(int*)", race.Message);
        Assert.Contains("CalcTest_Races_Test::TestBody()", race.Functions);
        Assert.Contains("Location is global 'n'", race.Report);
    }

    [Fact]
    public void A_kind_with_no_access_is_named_by_its_first_place_in_the_project()
    {
        Assert.Equal("lock-order-inversion (potential deadlock) at l.cpp:4", Assert.Single(RaceReports.Read(TsanLockOrder)).Name);
    }

    // The detector tells whichever side it catches second first, and the addresses change: it is the same race.
    [Fact]
    public void One_race_told_twice_is_one_whichever_side_comes_first()
    {
        var swapped = GoInATest.Replace("a.go:5 +0x35", "a.go:X").Replace("a.go:6 +0xfa", "a.go:5 +0x35").Replace("a.go:X", "a.go:6 +0xfa").Replace("0x00c0000182e8", "0x00c000aaaaaa");

        Assert.Single(RaceReports.Read(GoInATest + "\n" + swapped));
        Assert.Equal(3, RaceReports.Read(GoInATest + "\n" + GoOutside + "\r\n" + Tsan.ReplaceLineEndings("\r\n")).Length);
    }

    // halt_on_error, or a kill: the closing line never came.
    [Fact]
    public void A_report_that_was_cut_off_still_counts()
    {
        var cut = GoInATest[..GoInATest.IndexOf("Goroutine 15 (running)", StringComparison.Ordinal)];

        Assert.Equal(["data race at a.go:5 and a.go:6", "data race at c.go:6 and c.go:7"], RaceReports.Read(cut + GoOutside).Select(r => r.Name));
    }

    // Both tests race in the helper they share: each is told.
    [Fact]
    public void The_same_places_reached_from_two_tests_are_two_reports()
    {
        var races = RaceReports.Read(GoInATest + "\n" + GoInATest.Replace("a.TestPar1", "a.TestPar3"));

        Assert.Equal(2, races.Length);
        Assert.Equal(races[0].Name, races[1].Name);
    }

    [Fact]
    public void A_heading_without_a_stack_is_no_report() => Assert.Empty(RaceReports.Read("WARNING: DATA RACE\nis what go prints\n"));

    private const string GoLine = "    testing.go:1712: race detected during execution of test\n";

    /// <summary>What go 1.26 told of a test that only ran beside a race: its line, and nothing else of the test's.</summary>
    private const string Beside = "=== RUN   TestBeside\n=== PAUSE TestBeside\n=== CONT  TestBeside\n" + GoLine + "--- FAIL: TestBeside (0.00s)\n";

    private static string? Caught(string output, string printed, params (string, string)[] subtests) =>
        GoDriver.CaughtBeside("TestBeside", [("TestBeside", output), .. subtests], ["TestBeside", "TestPar1", "TestPar2"], RaceReports.Read(printed));

    [Fact]
    public void A_test_with_only_gos_line_is_caught_beside_another_tests_race()
    {
        const string told = "caught beside data race: read at a.go:5 in example.com/r/a.Bump.func1, write at a.go:6 in example.com/r/a.Bump";

        Assert.Equal(told, Caught(Beside, GoInATest));
        Assert.Equal(told, Caught(Beside.ReplaceLineEndings("\r\n"), GoInATest));
        // go gives the report to whichever test prints, so this one's output can hold the whole of it.
        Assert.Equal(told, Caught(Beside.Replace(GoLine, GoInATest[GoInATest.IndexOf("=====", StringComparison.Ordinal)..] + "\n"), GoInATest));
    }

    // As go cut its reports on a busy machine, between lines and within one.
    [Theory]
    [InlineData(GoLine + "==================\n")]
    [InlineData("WARNING: DATA RACE" + GoLine)]
    [InlineData("Previous write at 0x00c000286008 by " + GoLine + "goroutine 23:\n  example.com/r/a.Bump()\n      /home/dev/r/a/a.go:6 +0xfa\n\nGoroutine 15 (running) created at:\n")]
    public void A_piece_of_the_races_report_is_not_the_tests_own_failure(string printed) => Assert.NotNull(Caught(Beside.Replace(GoLine, printed), GoInATest));

    [Theory]
    [InlineData("    a_test.go:9: want 3\n" + GoLine)]
    [InlineData(GoLine + "panic: want 3\n")]
    [InlineData("Read at 0x00c000286008 by     a_test.go:9: want 3\n" + GoLine)]
    [InlineData("==================\nWARNING: DATA RACE\n    a_test.go:9: want foo()\n==================\n" + GoLine)]
    [InlineData("")]
    public void A_test_with_another_failure_line_or_without_gos_stays_a_failure(string printed) => Assert.Null(Caught(Beside.Replace(GoLine, printed), GoInATest));

    [Fact]
    public void A_test_stays_a_failure_unless_every_race_is_another_tests()
    {
        Assert.Null(Caught(Beside, ""));
        Assert.Null(Caught(Beside, GoOutside));
        Assert.Null(Caught(Beside, GoInATest + "\n" + GoOutside));
        Assert.Null(Caught(Beside, GoInATest.Replace("TestPar1", "TestBeside")));
        Assert.Null(Caught(Beside, GoInATest.Replace("TestPar1", "TestMain")));
    }

    // go prints its line under the test or a subtest, and a subtest's own words only under the subtest.
    [Fact]
    public void A_subtest_that_failed_by_itself_keeps_its_test_a_failure()
    {
        const string failed = "--- FAIL: TestBeside/bad (0.00s)\n";

        Assert.Null(Caught(Beside, GoInATest, ("TestBeside/bad", "    a_test.go:9: want 3\n" + failed)));
        Assert.Null(Caught(Beside, GoInATest, ("TestBeside/bad", failed)));
        Assert.NotNull(Caught(Beside.Replace(GoLine, ""), GoInATest, ("TestBeside/bad", GoLine + failed)));
        Assert.NotNull(Caught(Beside.Replace(GoLine, ""), GoInATest, ("TestBeside/bad", failed), ("TestBeside/bad/deep", GoLine + failed)));
    }

    [Fact]
    public void Output_with_no_report_has_none() => Assert.Empty(RaceReports.Read("==================\nthe data race we fixed\n==================\n"));
}
