// Package report depends on calc, so a change to calc reaches its tests.
package report

import "example.com/sample/calc"

func Total(xs ...int) int {
	t := 0
	for _, x := range xs {
		t = calc.Add(t, x)
	}
	return t
}
