import { defineConfig } from 'vitest/config';

// The model's driver: statewalk starts it through the kit's CLI, one file, one worker.
export default defineConfig({
  test: {
    environment: 'jsdom',
    include: ['models/**/*.model.test.ts'],
    maxWorkers: 1,
    minWorkers: 1,
    testTimeout: 600_000,
  },
});
