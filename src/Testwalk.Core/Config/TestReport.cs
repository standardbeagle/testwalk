namespace Testwalk.Config;

/// <summary>
/// The format a test command leaves its reports in, so the tests it ran can be counted:
/// <see cref="Trx"/> (vstest), <see cref="Junit"/> (JUnit XML, which most runners write).
/// <see cref="None"/> says the command runs no tests and its exit alone judges it.
/// </summary>
public enum TestReport { None, Trx, Junit }
