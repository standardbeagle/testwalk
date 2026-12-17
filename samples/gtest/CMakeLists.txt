cmake_minimum_required(VERSION 3.20)
project(testwalk_sample_gtest CXX)
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_EXPORT_COMPILE_COMMANDS ON)

include(FetchContent)
FetchContent_Declare(googletest
  URL https://github.com/google/googletest/archive/refs/tags/v1.15.2.tar.gz
  DOWNLOAD_EXTRACT_TIMESTAMP TRUE)
set(INSTALL_GTEST OFF CACHE BOOL "" FORCE)
set(BUILD_GMOCK OFF CACHE BOOL "" FORCE)
FetchContent_MakeAvailable(googletest)

add_library(calc src/calc.cpp)
target_include_directories(calc PUBLIC src)

add_executable(calc_test tests/calc_test.cpp)
target_link_libraries(calc_test calc GTest::gtest_main)
add_executable(report_test tests/report_test.cpp)
target_link_libraries(report_test calc GTest::gtest_main)

enable_testing()
include(GoogleTest)
gtest_discover_tests(calc_test)
gtest_discover_tests(report_test)

# A CTest name with spaces, declared in two directories: gtest names a parameterised case by its parameter's
# printout, which can hold spaces, and two parameters can print alike, so a project's ctest can list one name twice.
add_test(NAME "calc adds (spaced)" COMMAND calc_test --gtest_filter=CalcTest.Adds)
add_subdirectory(tests/again)
