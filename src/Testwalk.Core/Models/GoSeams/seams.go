// Package seams holds the pause points that let a statewalk race model drive this project's real code through one
// exact interleaving. `testwalk init models go --seams` wrote it; it is yours to change.
//
// A pause point sits between two steps that something else can come between (a lock released, a row read, a file
// closed). At the call site it is always written with its guard:
//
//	if seams.Enabled {
//		seams.At("orders.approve.read")
//	}
//
// Enabled is a constant, false in every build without the statewalk tag. The compiler then removes the whole branch,
// so a normal program holds no call, no point name and no symbol of this package; absence_test.go checks that on the
// built programs. Without the guard an inlined call would still leave the name behind.
//
// Give a point a dotted name that appears nowhere else: the check looks for the name in the program's bytes.
//
// Only `-tags statewalk` compiles seams_on.go, where a driver arms a point (Arm), starts a step in a goroutine, and
// waits until the step parks there, ends, or is blocked (Settle). A driver that needs unexported functions can be the
// package's own test binary: a _test.go file with `//go:build statewalk`, built by `go test -c -tags statewalk`, whose
// test speaks statewalk's protocol on stdin and stdout and calls os.Exit(0) after `bye`, so that the test
// framework's own last line never reaches stdout.
package seams
