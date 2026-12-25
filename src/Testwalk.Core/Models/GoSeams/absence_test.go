//go:build !statewalk

package seams

import (
	"bytes"
	"io/fs"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"strings"
	"testing"
)

// builds are the flags this project's programs are built with, by name. Put your release's own flags here: the check
// proves what it builds, nothing else.
var builds = map[string][]string{
	"default": nil,
	"release": {"-trimpath", "-ldflags=-s -w"},
}

var atCall = regexp.MustCompile(`\bseams\.At\(\s*"([^"]+)"`)

// TestNoPausePointIsInANormalBuild builds every program of the module and looks for the pause points' names and this
// package's symbols in the bytes. The same search on a build with the statewalk tag has to find every point, so it
// cannot pass by looking for the wrong thing.
func TestNoPausePointIsInANormalBuild(t *testing.T) {
	if testing.Short() {
		t.Skip("builds the module's programs")
	}
	root := filepath.Dir(run(t, ".", "go", "env", "GOMOD"))
	symbol := run(t, ".", "go", "list", ".") + "."
	points := pointsUnder(t, root)
	if len(points) == 0 {
		t.Skip("no seams.At(\"...\") in the sources yet")
	}
	programs := strings.Fields(run(t, root, "go", "list", "-f", `{{if eq .Name "main"}}{{.ImportPath}}{{end}}`, "./..."))
	if len(programs) == 0 {
		t.Fatal("the module has no program to look into; build one that uses the packages with pause points")
	}

	dir := t.TempDir()
	missing := map[string]bool{}
	for _, point := range points {
		missing[point] = true
	}
	tagged := false
	for _, program := range programs {
		for name, flags := range builds {
			bin := build(t, root, dir, program, flags...)
			for _, trace := range append([]string{symbol}, points...) {
				if bytes.Contains(bin, []byte(trace)) {
					t.Errorf("%s, %s build: holds %q; is every seams.At inside `if seams.Enabled { ... }`?", program, name, trace)
				}
			}
		}
		bin := build(t, root, dir, program, "-tags", "statewalk")
		tagged = tagged || bytes.Contains(bin, []byte(symbol))
		for _, point := range points {
			if bytes.Contains(bin, []byte(point)) {
				delete(missing, point)
			}
		}
	}
	for point := range missing {
		t.Errorf("point %q is in no program built with -tags statewalk, so its absence proves nothing", point)
	}
	if !tagged {
		t.Errorf("no program built with -tags statewalk holds %q, so its absence proves nothing", symbol)
	}
}

// pointsUnder lists the points named in the module's sources, tests left out.
func pointsUnder(t *testing.T, root string) []string {
	t.Helper()
	here, err := os.Stat(".")
	if err != nil {
		t.Fatal(err)
	}
	seen := map[string]bool{}
	var points []string
	err = filepath.WalkDir(root, func(path string, d fs.DirEntry, err error) error {
		if err != nil {
			return err
		}
		if d.IsDir() {
			if path == root {
				return nil
			}
			// What the go command leaves out of ./... too, other modules included, and this package, whose comment
			// shows how a point is written.
			info, err := d.Info()
			if err != nil {
				return err
			}
			_, notModule := os.Stat(filepath.Join(path, "go.mod"))
			if name := d.Name(); os.SameFile(info, here) || notModule == nil || name == "vendor" || name == "testdata" || name[0] == '.' || name[0] == '_' {
				return filepath.SkipDir
			}
			return nil
		}
		if !strings.HasSuffix(path, ".go") || strings.HasSuffix(path, "_test.go") {
			return nil
		}
		source, err := os.ReadFile(path)
		if err != nil {
			return err
		}
		for _, call := range atCall.FindAllSubmatch(source, -1) {
			if point := string(call[1]); !seen[point] {
				seen[point] = true
				points = append(points, point)
			}
		}
		return nil
	})
	if err != nil {
		t.Fatal(err)
	}
	return points
}

func build(t *testing.T, root, dir, program string, flags ...string) []byte {
	t.Helper()
	path := filepath.Join(dir, "program")
	run(t, root, "go", append(append([]string{"build", "-o", path}, flags...), program)...)
	bin, err := os.ReadFile(path)
	if err != nil {
		t.Fatal(err)
	}
	return bin
}

func run(t *testing.T, dir, name string, args ...string) string {
	t.Helper()
	cmd := exec.Command(name, args...)
	cmd.Dir = dir
	var stderr bytes.Buffer
	cmd.Stderr = &stderr
	out, err := cmd.Output()
	if err != nil {
		t.Fatalf("%s %s: %v\n%s%s", name, strings.Join(args, " "), err, out, stderr.String())
	}
	return strings.TrimSpace(string(out))
}
