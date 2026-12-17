import { defineConfig } from 'vitest/config';
import os from 'node:os';

export default defineConfig({
  test: {
    // Capped at 4 workers, so the sample never takes the whole host.
    maxWorkers: Math.max(1, Math.min(4, os.availableParallelism())),
    minWorkers: 1,
  },
});
