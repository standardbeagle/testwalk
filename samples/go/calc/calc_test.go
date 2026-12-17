package calc

import (
	"os"
	"testing"
)

func TestAdd(t *testing.T) {
	if Add(2, 2) != 4 {
		t.Fatal("2+2 is not 4")
	}
}

// SAMPLE_FAIL names a test to fail.
func TestSub(t *testing.T) {
	if os.Getenv("SAMPLE_FAIL") == "TestSub" {
		t.Fatal("asked to fail")
	}
	if Sub(2, 2) != 0 {
		t.Fatal("2-2 is not 0")
	}
}

// SAMPLE_FLAKY_FILE makes it fail the first time it runs (the file absent) and pass after.
func TestFlaky(t *testing.T) {
	if f := os.Getenv("SAMPLE_FLAKY_FILE"); f != "" {
		if _, err := os.Stat(f); err != nil {
			os.WriteFile(f, []byte("ran"), 0o644)
			t.Fatal("fails the first time")
		}
	}
}

func TestSkipped(t *testing.T) { t.Skip("shows a skip") }
