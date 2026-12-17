// testwalk's live reporter for Playwright (written by testwalk's playwright driver; not to be edited).
// One line per finished test on stdout, prefixed so the driver tells it from the run's own output.
export default class TestwalkReporter {
  printsToStdio() { return true; }
  onTestEnd(test, result) {
    const titles = test.titlePath().slice(3);
    const error = result.errors && result.errors[0];
    const line = {
      file: test.location.file,
      titles,
      project: test.parent && test.parent.project ? test.parent.project().name : null,
      status: result.status,
      expected: test.expectedStatus,
      retry: result.retry,
      duration: result.duration / 1000,
      message: error ? String(error.message || '') : null,
      stack: error && error.stack ? String(error.stack) : null,
    };
    process.stdout.write('@@testwalk ' + JSON.stringify(line) + '\n');
  }
}
