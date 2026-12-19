import { defineConfig } from 'vitest/config';
import os from 'node:os';

// The unit tests. The model's test file runs under vitest.models.config.ts, started by the driver.
export default defineConfig({
  test: {
    environment: 'jsdom',
    include: ['src/**/*.test.{ts,tsx}'],
    // Never more workers than the cores the job was given (FLEET_RUN_CORES), and at most 4.
    maxWorkers: Math.max(1, Math.min(Number(process.env.FLEET_RUN_CORES) || os.availableParallelism(), 4)),
    minWorkers: 1,
  },
});
