//go:build !statewalk

package seams

// Enabled is false in every normal build: `if seams.Enabled { ... }` compiles to nothing.
const Enabled = false

// At does nothing in a normal build. Its calls sit behind `if seams.Enabled`, so none remain. It is never inlined: a call
// without that guard would vanish or stay by the compiler's choice, and absence_test.go has to find every one.
//
//go:noinline
func At(string) {}
