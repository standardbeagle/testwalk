# The same name as the top-level test (see ../../CMakeLists.txt).
add_test(NAME "calc adds (spaced)" COMMAND calc_test --gtest_filter=CalcTest.Adds)
