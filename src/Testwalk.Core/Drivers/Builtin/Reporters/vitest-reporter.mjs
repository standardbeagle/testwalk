// testwalk's live reporter for Vitest (written by testwalk's vitest driver; not to be edited).
// One line per finished test on stdout, prefixed so the driver tells it from the run's own output.
export default class TestwalkReporter {
  onTestCaseResult(testCase) {
    const result = testCase.result();
    const diagnostic = testCase.diagnostic();
    const error = result.errors && result.errors[0];
    const line = {
      file: testCase.module.moduleId,
      name: testCase.fullName,
      state: result.state,
      duration: diagnostic ? diagnostic.duration : null,
      message: error ? String(error.message || error) : null,
      stack: error && error.stack ? String(error.stack) : null,
    };
    process.stdout.write('@@testwalk ' + JSON.stringify(line) + '\n');
  }
}
