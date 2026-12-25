//go:build !statewalk

package seams

import (
	"bytes"
	"go/ast"
	"go/parser"
	"go/token"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
	"testing"
)

// builds are the ways this project's programs are built: the build tags, and the other flags. Put your release's own
// here: the check proves what it builds, for this system, and nothing else. A module of its own in a subdirectory is
// not looked at.
var builds = []struct {
	name, tags string
	flags      []string
}{
	{name: "default"},
	{name: "release", flags: []string{"-trimpath", "-ldflags=-s -w"}},
}

// TestNoPausePointIsInANormalBuild builds every program of the module and looks for the pause points' names and this
// package's symbols in the bytes. The same search on a build with the statewalk tag has to find every point, so it
// cannot pass by looking for the wrong thing.
func TestNoPausePointIsInANormalBuild(t *testing.T) {
	if testing.Short() {
		t.Skip("builds the module's programs")
	}
	root := filepath.Dir(run(t, ".", "go", "env", "GOMOD"))
	seams := run(t, ".", "go", "list", ".")
	symbol := seams + "."
	dir := t.TempDir()
	found := 0
	for _, b := range builds {
		tagged := strings.TrimPrefix(b.tags+",statewalk", ",")
		points := pointsIn(t, root, seams, tagged)
		found += len(points)
		for _, program := range programs(t, root, b.tags) {
			bin := build(t, root, dir, program, b.tags, b.flags)
			for _, trace := range append([]string{symbol}, points...) {
				if bytes.Contains(bin, []byte(trace)) {
					t.Errorf("%s, %s build: holds %q; is every seams.At inside `if seams.Enabled { ... }`?", program, b.name, trace)
				}
			}
		}
		if len(points) == 0 {
			continue
		}
		var all []byte
		for _, program := range programs(t, root, tagged) {
			all = append(all, build(t, root, dir, program, tagged, b.flags)...)
		}
		for _, trace := range append([]string{symbol}, points...) {
			if !bytes.Contains(all, []byte(trace)) {
				t.Errorf("%s build with the statewalk tag: %q is in no program, so its absence proves nothing; a program of this module has to use the package it is in", b.name, trace)
			}
		}
	}
	if found == 0 && !t.Failed() {
		t.Skip("no pause point in the sources yet")
	}
}

// programs lists the module's main packages in a build with these tags.
func programs(t *testing.T, root, tags string) []string {
	t.Helper()
	return strings.Fields(run(t, root, "go", "list", "-tags", tags, "-f", `{{if eq .Name "main"}}{{.ImportPath}}{{end}}`, "./..."))
}

// pointsIn lists the points in the files that a build with these tags compiles.
func pointsIn(t *testing.T, root, seams, tags string) []string {
	t.Helper()
	seen := map[string]bool{}
	var points []string
	files := run(t, root, "go", "list", "-tags", tags, "-f", `{{$dir := .Dir}}{{range .GoFiles}}{{$dir}}/{{.}}{{"\n"}}{{end}}{{range .CgoFiles}}{{$dir}}/{{.}}{{"\n"}}{{end}}`, "./...")
	for _, path := range strings.Split(files, "\n") {
		if path = strings.TrimSpace(path); path == "" {
			continue
		}
		set := token.NewFileSet()
		file, err := parser.ParseFile(set, path, nil, 0)
		if err != nil {
			t.Fatal(err)
		}
		name := ""
		for _, imported := range file.Imports {
			if p, _ := strconv.Unquote(imported.Path.Value); p == seams {
				name = "seams"
				if imported.Name != nil {
					name = imported.Name.Name
				}
			}
		}
		if name == "" {
			continue
		}
		ast.Inspect(file, func(n ast.Node) bool {
			call, ok := n.(*ast.CallExpr)
			if !ok {
				return true
			}
			at, ok := call.Fun.(*ast.SelectorExpr)
			if !ok || at.Sel.Name != "At" || len(call.Args) != 1 {
				return true
			}
			if of, ok := at.X.(*ast.Ident); !ok || of.Name != name {
				return true
			}
			literal, ok := call.Args[0].(*ast.BasicLit)
			if !ok {
				t.Errorf("%s: write the point's name as a literal, so that this test can look for it", set.Position(call.Pos()))
				return true
			}
			if point, err := strconv.Unquote(literal.Value); err == nil && !seen[point] {
				seen[point] = true
				points = append(points, point)
			}
			return true
		})
	}
	return points
}

func build(t *testing.T, root, dir, program, tags string, flags []string) []byte {
	t.Helper()
	path := filepath.Join(dir, "program")
	run(t, root, "go", append(append([]string{"build", "-o", path, "-tags", tags}, flags...), program)...)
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
