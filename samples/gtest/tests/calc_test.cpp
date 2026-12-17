#include <cstdlib>
#include <fstream>
#include <string>
#include <gtest/gtest.h>
#include "calc.h"

TEST(CalcTest, Adds) { EXPECT_EQ(add(2, 2), 4); }

// SAMPLE_FAIL names a test to fail.
TEST(CalcTest, Subtracts) {
  const char* fail = std::getenv("SAMPLE_FAIL");
  if (fail && std::string(fail) == "Subtracts") FAIL() << "asked to fail";
  EXPECT_EQ(sub(2, 2), 0);
}

// SAMPLE_FLAKY_FILE makes it fail the first time it runs (the file absent) and pass after.
TEST(CalcTest, Flaky) {
  const char* file = std::getenv("SAMPLE_FLAKY_FILE");
  if (file && !std::ifstream(file).good()) {
    std::ofstream(file) << "ran";
    FAIL() << "fails the first time";
  }
}

TEST(CalcTest, Skipped) { GTEST_SKIP() << "shows a skip"; }
