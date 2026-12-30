// Pause points that let a statewalk race model drive this project's real code through one exact interleaving.
// `testwalk init models cpp --seams` wrote this file; it is yours to change. It needs C++17 and nothing else.
//
// A pause point sits between two steps that something else can come between (a lock released, a row read, a file closed):
//
//   #include "models/seams/statewalk_seams.hpp"
//   STATEWALK_SEAM("orders.approve.read");
//
// Without STATEWALK_SEAMS defined the macro is nothing: a normal program holds no call, no point name and no code of
// this file. absence_test.cpp checks that on the built programs, and looks for each point's name in their bytes, so
// give it a dotted name that appears nowhere else. Only the driver's build defines STATEWALK_SEAMS, for every source of
// a program alike. With CMake, a second program of the same sources, and the two tests:
//
//   add_executable(app_seams ${APP_SOURCES})
//   target_compile_definitions(app_seams PRIVATE STATEWALK_SEAMS)
//   add_executable(seams_test models/seams/seams_test.cpp)
//   add_executable(absence_test models/seams/absence_test.cpp)
//   add_test(NAME pause_points COMMAND seams_test)
//   add_test(NAME no_pause_point_in_a_normal_build
//            COMMAND absence_test ${CMAKE_SOURCE_DIR} --normal $<TARGET_FILE:app> --driven $<TARGET_FILE:app_seams>)
//
// A driver in the same process arms a point, starts a step and waits until it parks there, ends or is blocked:
//
//   statewalk_seams::arm("orders.approve.read");
//   auto step = std::async(std::launch::async, [] { approve(7); });
//   auto outcome = statewalk_seams::settle(step);
//   if (outcome.kind == statewalk_seams::Kind::parked) outcome.release();
//
// For a step in another process it uses a SeamDirectory: it starts the process with the variables of environment_for,
// and arms, settles and lets go through files in one folder. The files and variables are those of .NET's
// Statewalk.Seams, so either side can be in another language.
#pragma once

#ifndef STATEWALK_SEAMS

#define STATEWALK_SEAM(point) ((void)0)

#else

#define STATEWALK_SEAM(point) ::statewalk_seams::at("" point) // "" point: a literal, which absence_test.cpp can look for

#include <algorithm>
#include <cctype>
#include <chrono>
#include <condition_variable>
#include <cstdlib>
#include <deque>
#include <filesystem>
#include <fstream>
#include <functional>
#include <future>
#include <map>
#include <mutex>
#include <optional>
#include <set>
#include <stdexcept>
#include <string>
#include <thread>
#include <utility>
#include <vector>
#ifdef _WIN32
#include <process.h>
#else
#include <unistd.h>
#endif

namespace statewalk_seams {

inline constexpr const char* directory_variable = "STATEWALK_SEAMS_DIR";
inline constexpr const char* actor_variable = "STATEWALK_SEAMS_ACTOR";
// How long a point waits for a driver in another process, so that a dead driver never wedges a product.
inline constexpr std::chrono::milliseconds max_pause{120'000};
// How long a point waits for a driver in its own process. Then it throws in the step, so that a failed driver ends.
inline constexpr std::chrono::milliseconds max_held{20'000};
// How long without a park or an end until a step counts as blocked.
inline constexpr std::chrono::milliseconds settle_window{400};
inline constexpr std::chrono::milliseconds poll{5};

enum class Kind { parked, ended, blocked };

// How a step settled: it parked at an armed point, it ended, or neither happened within the window, so it waits for
// something (a lock that a parked step holds, for example).
struct Outcome {
    Kind kind;
    std::string point;             // where it parked
    std::function<void()> release; // lets it go on; empty when it did not park
};

namespace detail {

using Clock = std::chrono::steady_clock;

struct State {
    std::mutex mutex;
    std::condition_variable changed;
    std::map<std::string, int> armed;                     // point -> arrivals still to park; negative: every arrival
    std::set<unsigned long> held;                         // parked and not released
    std::deque<std::pair<unsigned long, std::string>> pending; // parked and not yet returned by settle, oldest first
    unsigned long last = 0;
};

// Never destroyed: a step may still be parked when the program ends.
inline State& state() {
    static State& the = *new State;
    return the;
}

inline void touch(const std::filesystem::path& path) {
    if (!std::ofstream(path)) throw std::runtime_error("cannot write " + path.string());
}

inline std::filesystem::path go_of(std::filesystem::path hit) { return hit.replace_extension(".go"); }

inline void reach(const std::filesystem::path& directory, const std::string& actor, const std::string& point) {
#ifdef _WIN32
    const auto pid = std::to_string(_getpid());
#else
    const auto pid = std::to_string(getpid());
#endif
    const auto hit = directory / (actor + "." + point + "." + pid + ".hit");
    std::error_code error;
    std::filesystem::rename(directory / (actor + "." + point + ".arm"), hit, error); // so exactly one process takes the arm
    if (error) return;
    const auto limit = Clock::now() + max_pause;
    while (!std::filesystem::exists(go_of(hit), error) && Clock::now() < limit) std::this_thread::sleep_for(poll);
    // The hit first: while it is there, its go beside it says that it was let go.
    std::filesystem::remove(hit, error);
    std::filesystem::remove(go_of(hit), error);
}

} // namespace detail

// What STATEWALK_SEAM calls: holds the calling thread when a driver armed the point, until the driver lets it go. Never
// inlined, so that a driven program holds each name as it is written.
#if defined(_MSC_VER)
__declspec(noinline)
#elif defined(__GNUC__) && !defined(__clang__)
__attribute__((noinline, noclone))
#else
__attribute__((noinline))
#endif
inline void at(const char* point) {
    auto& s = detail::state();
    {
        std::unique_lock lock(s.mutex);
        if (const auto armed = s.armed.find(point); armed != s.armed.end() && armed->second != 0) {
            if (armed->second > 0) --armed->second;
            const auto id = ++s.last;
            s.held.insert(id);
            s.pending.emplace_back(id, point);
            s.changed.notify_all();
            if (s.changed.wait_for(lock, max_held, [&] { return s.held.count(id) == 0; })) return;
            s.held.erase(id);
            throw std::runtime_error(std::string("statewalk seams: parked at ") + point + " and never let go");
        }
    }
    const char* directory = std::getenv(directory_variable);
    const char* actor = std::getenv(actor_variable);
    if (directory && *directory && actor && *actor) detail::reach(directory, actor, point);
}

// Parks the next n arrivals at point; a negative n parks every arrival, and 0 none.
inline void arm(const std::string& point, int n = 1) {
    auto& s = detail::state();
    std::lock_guard lock(s.mutex);
    s.armed[point] = n;
}

// Disarms every point and releases all that is parked: what a driver's reset calls between two scenarios. The released
// steps run on; wait for the end of each before the next arm, or one of them parks in the new scenario.
inline void reset() {
    auto& s = detail::state();
    std::lock_guard lock(s.mutex);
    s.armed.clear();
    s.pending.clear();
    s.held.clear();
    s.changed.notify_all();
}

// Waits until step parks or ends, or until window is over. An arrival belongs to the step that was started or released
// last, so let one step go at a time. Once a blocked step goes on, two run: arm a different point for each.
template <class T>
Outcome settle(const std::future<T>& step, std::chrono::milliseconds window = settle_window) {
    auto& s = detail::state();
    const auto limit = detail::Clock::now() + window;
    std::unique_lock lock(s.mutex);
    while (true) {
        const bool ended = step.wait_for(std::chrono::seconds(0)) == std::future_status::ready;
        const bool late = detail::Clock::now() >= limit;
        if (!s.pending.empty()) {
            auto [id, point] = s.pending.front();
            s.pending.pop_front();
            return {Kind::parked, point, [id = id] {
                        auto& s = detail::state();
                        std::lock_guard lock(s.mutex);
                        s.held.erase(id);
                        s.changed.notify_all();
                    }};
        }
        if (ended) return {Kind::ended, {}, {}};
        if (late) return {Kind::blocked, {}, {}};
        s.changed.wait_for(lock, poll);
    }
}

// Pause points across processes, through files in one folder that the driver owns: <actor>.<point>.arm: armed;
// <actor>.<point>.<pid>.hit: parked there; <actor>.<point>.<pid>.go: let go. An actor's name holds no dot.
class SeamDirectory {
public:
    explicit SeamDirectory(const std::filesystem::path& path) : path_(std::filesystem::absolute(path)) {
        std::filesystem::create_directories(path_);
    }

    // The variables to start actor's process with.
    std::vector<std::pair<std::string, std::string>> environment_for(const std::string& actor) const {
        check(actor);
        return {{directory_variable, path_.string()}, {actor_variable, actor}};
    }

    // actor's process stops at point, the next time it reaches it.
    void arm(const std::string& actor, const std::string& point) const {
        check(actor);
        detail::touch(path_ / (actor + "." + point + ".arm"));
    }

    // The point where actor is parked.
    std::optional<std::string> parked_at(const std::string& actor) const {
        const auto hit = this->hit(actor);
        if (!hit) return std::nullopt;
        const auto name = hit->stem().stem().string(); // without .hit and the pid
        return name.substr(actor.size() + 1);
    }

    // Waits until actor parks or its process has ended (what ended says), or until window is over.
    Outcome settle(const std::string& actor, const std::function<bool()>& ended, std::chrono::milliseconds window = settle_window) const {
        const auto limit = detail::Clock::now() + window;
        while (true) {
            const bool late = detail::Clock::now() >= limit;
            if (ended()) return {Kind::ended, {}, {}};
            if (const auto point = parked_at(actor)) return {Kind::parked, *point, [folder = *this, actor] { folder.go(actor); }};
            if (late) return {Kind::blocked, {}, {}};
            std::this_thread::sleep_for(poll);
        }
    }

    // Lets a parked actor go on. False when it was not parked.
    bool go(const std::string& actor) const {
        const auto hit = this->hit(actor);
        if (hit) detail::touch(detail::go_of(*hit));
        return hit.has_value();
    }

    // Disarms every point and lets every parked process go.
    void reset() const {
        std::error_code gone; // its process may have taken an arm since the folder was read
        for (const auto& file : files()) {
            if (file.extension() == ".arm") std::filesystem::remove(file, gone);
            if (file.extension() == ".hit") detail::touch(detail::go_of(file));
        }
    }

private:
    std::vector<std::filesystem::path> files() const {
        std::vector<std::filesystem::path> found;
        for (const auto& entry : std::filesystem::directory_iterator(path_)) found.push_back(entry.path());
        return found;
    }

    std::optional<std::filesystem::path> hit(const std::string& actor) const {
        check(actor);
        for (const auto& file : files()) {
            if (file.extension() != ".hit" || file.filename().string().rfind(actor + ".", 0) != 0) continue;
            // Looked at again after its go: a process that was let go removes the hit first, then the go.
            if (!std::filesystem::exists(detail::go_of(file)) && std::filesystem::exists(file)) return file;
        }
        return std::nullopt;
    }

    static void check(const std::string& actor) {
        const auto allowed = [](unsigned char c) { return std::isalnum(c) || c == '_' || c == '-'; };
        if (actor.empty() || !std::all_of(actor.begin(), actor.end(), allowed))
            throw std::invalid_argument("an actor's name is letters, digits, '_' and '-': '" + actor + "'");
    }

    std::filesystem::path path_;
};

} // namespace statewalk_seams

#endif
