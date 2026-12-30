// A normal build holds no pause point: looks for the name of each STATEWALK_SEAM("...") of the sources, and for the
// machinery's own text, in the bytes of the built programs.
// c++ -std=c++17 models/seams/absence_test.cpp -o absence_test
// ./absence_test . --normal build/app... --driven build/app_seams...
// The driven programs are those with STATEWALK_SEAMS defined: every point has to be in one of them, so that the search
// cannot pass by looking for the wrong thing. Give it the programs you ship, as you ship them.
#include <algorithm>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <iterator>
#include <regex>
#include <set>
#include <string>
#include <vector>

namespace fs = std::filesystem;

// Folders that hold none of the project's own sources. Add yours; one that starts with a dot is passed over too.
static const std::set<std::string> skip = {"build", "out", "_deps", "third_party", "vendor", "node_modules"};

// A text that is in every program with a pause point in it, and in no other.
static const std::string machinery = "STATEWALK_SEAMS_DIR";

static std::string bytes(const fs::path& path) {
    std::ifstream file(path, std::ios::binary);
    if (!file) {
        std::cerr << "cannot read " << path << "\n";
        std::exit(2);
    }
    return {std::istreambuf_iterator<char>(file), {}};
}

static std::set<std::string> points_in(const fs::path& root) {
    static const std::set<std::string> kinds = {".c", ".cc", ".cpp", ".cxx", ".h", ".hh", ".hpp", ".hxx", ".ipp", ".inl"};
    static const std::regex comment(R"(^\s*//.*)"), call(R"re(STATEWALK_SEAM\s*\(\s*"([^"]+)"\s*\))re");
    std::set<std::string> points;
    for (auto at = fs::recursive_directory_iterator(root); at != fs::recursive_directory_iterator(); ++at) {
        const auto name = at->path().filename().string();
        if (at->is_directory()) {
            const auto inside = fs::relative(at->path(), root).generic_string();
            if (inside == "models/seams" || inside == "models/driver" || skip.count(name) || name[0] == '.' || fs::exists(at->path() / "CMakeCache.txt")) at.disable_recursion_pending();
            continue;
        }
        if (!kinds.count(at->path().extension().string())) continue;
        std::ifstream file(at->path());
        std::string code; // without its comment lines, and whole: a call may go over two lines
        for (std::string line; std::getline(file, line);)
            if (!std::regex_match(line, comment)) code += line + "\n";
        for (std::sregex_iterator m(code.begin(), code.end(), call), end; m != end; ++m) points.insert((*m)[1]);
    }
    return points;
}

int main(int argc, char** argv) {
    std::vector<fs::path> normal, driven, *into = nullptr;
    for (int i = 2; i < argc; ++i) {
        const std::string arg = argv[i];
        if (arg == "--normal") into = &normal;
        else if (arg == "--driven") into = &driven;
        else if (into) into->push_back(arg);
    }
    if (normal.empty() || driven.empty()) {
        std::cerr << "usage: absence_test <sources> --normal <program>... --driven <program>...\n";
        return 2;
    }
    auto traces = points_in(argv[1]);
    const auto count = traces.size();
    traces.insert(machinery);
    int wrong = 0;
    for (const auto& program : normal) {
        const auto held = bytes(program);
        for (const auto& trace : traces) {
            if (held.find(trace) == std::string::npos) continue;
            std::cerr << program << " holds \"" << trace << "\": is it built with STATEWALK_SEAMS, or is the name in use elsewhere?\n";
            ++wrong;
        }
    }
    std::vector<std::string> all;
    for (const auto& program : driven) all.push_back(bytes(program));
    for (const auto& trace : traces) {
        if (count == 0) break; // no point that a driven program could hold
        if (std::any_of(all.begin(), all.end(), [&](const std::string& held) { return held.find(trace) != std::string::npos; })) continue;
        std::cerr << "\"" << trace << "\" is in no driven program, so its absence proves nothing\n";
        ++wrong;
    }
    if (wrong == 0 && count == 0) std::cout << "no pause point in the sources yet, nor in a normal program\n";
    else if (wrong == 0) std::cout << count << " pause points, in no normal program\n";
    return wrong == 0 ? 0 : 1;
}
