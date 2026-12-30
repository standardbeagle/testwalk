// The pause points work when they are compiled in: they park, let go, and stop a step in another process.
// c++ -std=c++17 -pthread models/seams/seams_test.cpp -o seams_test && ./seams_test
#ifndef STATEWALK_SEAMS
#define STATEWALK_SEAMS
#endif
#include "statewalk_seams.hpp"

#include <iostream>

using namespace std::chrono_literals;
namespace seams = statewalk_seams;

#define CHECK(condition) \
    do { \
        if (!(condition)) { \
            std::cerr << __FILE__ << ":" << __LINE__ << ": not so: " #condition "\n"; \
            std::_Exit(1); \
        } \
    } while (false)

static void an_armed_point_parks_and_an_unarmed_one_does_not() {
    seams::arm("test.first");
    auto step = std::async(std::launch::async, [] {
        STATEWALK_SEAM("test.other");
        STATEWALK_SEAM("test.first");
        STATEWALK_SEAM("test.first");
    });
    const auto parked = seams::settle(step, 20s);
    CHECK(parked.kind == seams::Kind::parked && parked.point == "test.first");
    CHECK(seams::settle(step, 50ms).kind == seams::Kind::blocked);
    parked.release();
    CHECK(seams::settle(step, 20s).kind == seams::Kind::ended);
    seams::reset();
}

static void reset_releases_what_is_parked_and_disarms() {
    seams::arm("test.reset", -1);
    auto step = std::async(std::launch::async, [] { STATEWALK_SEAM("test.reset"); });
    CHECK(seams::settle(step, 20s).kind == seams::Kind::parked);
    seams::reset();
    CHECK(seams::settle(step, 20s).kind == seams::Kind::ended);
    auto again = std::async(std::launch::async, [] { STATEWALK_SEAM("test.reset"); });
    CHECK(seams::settle(again, 20s).kind == seams::Kind::ended);
}

// The step is this same program, started with the argument "step" and its variables.
static void a_step_in_another_process_parks_through_a_folder(const std::string& program) {
    const auto place = std::filesystem::temp_directory_path() / ("seams-" + std::to_string(std::chrono::system_clock::now().time_since_epoch().count()));
    const seams::SeamDirectory folder(place);
    folder.arm("a1", "test.between");
    for (const auto& [name, value] : folder.environment_for("a1")) {
#ifdef _WIN32
        _putenv_s(name.c_str(), value.c_str());
#else
        setenv(name.c_str(), value.c_str(), 1);
#endif
    }
    const auto read = place / "read", written = place / "written";
    const auto command = "\"" + program + "\" step \"" + read.string() + "\" \"" + written.string() + "\"";
#ifdef _WIN32
    const auto line = "\"" + command + "\"";
#else
    const auto line = command;
#endif
    auto step = std::async(std::launch::async, [&] { return std::system(line.c_str()); });
    const auto ended = [&] { return step.wait_for(0s) == std::future_status::ready; };

    const auto parked = folder.settle("a1", ended, 20s);
    CHECK(parked.kind == seams::Kind::parked && parked.point == "test.between");
    CHECK(std::filesystem::exists(read) && !std::filesystem::exists(written));
    CHECK(folder.go("a1"));
    CHECK(folder.settle("a1", ended, 20s).kind == seams::Kind::ended);
    CHECK(step.get() == 0 && std::filesystem::exists(written));
    std::filesystem::remove_all(place);
}

int main(int argc, char** argv) {
    if (argc == 4 && std::string(argv[1]) == "step") {
        seams::detail::touch(argv[2]);
        STATEWALK_SEAM("test.between");
        seams::detail::touch(argv[3]);
        return 0;
    }
    an_armed_point_parks_and_an_unarmed_one_does_not();
    reset_releases_what_is_parked_and_disarms();
    a_step_in_another_process_parks_through_a_folder(std::filesystem::absolute(argv[0]).string());
    std::cout << "3 passed\n";
}
