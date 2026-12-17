import { defineConfig } from 'vitest/config';
import os from 'node:os';

export default defineConfig({
  test: {
    // At most 4 workers, and never more than the cores the job was given: a runner that books cores for it says how
    // many in FLEET_RUN_CORES (a CPU quota does not change os.availableParallelism()).
    maxWorkers: Math.max(1, Math.min(Number(process.env.FLEET_RUN_CORES) || os.availableParallelism(), 4)),
    minWorkers: 1,
  },
});
