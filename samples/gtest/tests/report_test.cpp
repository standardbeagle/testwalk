#include <gtest/gtest.h>
#include "report.h"

TEST(ReportTest, Totals) { EXPECT_EQ(total3(1, 2, 3), 6); }
