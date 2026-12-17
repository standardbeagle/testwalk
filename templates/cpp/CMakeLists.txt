cmake_minimum_required(VERSION 3.20)
project(orders_starter CXX)
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_EXPORT_COMPILE_COMMANDS ON)

include(FetchContent)
FetchContent_Declare(googletest
  URL https://github.com/google/googletest/archive/refs/tags/v1.15.2.tar.gz
  DOWNLOAD_EXTRACT_TIMESTAMP TRUE)
set(INSTALL_GTEST OFF CACHE BOOL "" FORCE)
set(BUILD_GMOCK OFF CACHE BOOL "" FORCE)
FetchContent_MakeAvailable(googletest)

add_library(orders src/orders.cpp)
target_include_directories(orders PUBLIC src)

# The product's public surface the model driver uses: one command per line on stdin, one answer per line.
add_executable(order_repl src/order_repl.cpp)
target_link_libraries(order_repl orders)

add_executable(orders_test tests/orders_test.cpp)
target_link_libraries(orders_test orders GTest::gtest_main)

enable_testing()
include(GoogleTest)
gtest_discover_tests(orders_test)
