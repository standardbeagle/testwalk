// testwalk-testing {{testwalk-version}} sha256:{{content-sha256}}: written by `testwalk init ts`; refresh it with init, never edit it.
//
// The env contract `testwalk` hands every tier, for Vitest and Playwright. Every value is read
// when it is used, so a tier without a service still reads the rest; a variable that is missing or
// empty throws naming it. Nothing here has a default: the runner provisions, the tests read.
import { appendFileSync } from 'node:fs';
import { join } from 'node:path';
import type { ViteUserConfig } from 'vitest/config';
import type { PlaywrightTestConfig } from '@playwright/test';

export interface OidcUser {
  username: string;
  password: string;
  subject: string;
}

export interface Services {
  run: string;
  tier: string;
  /** The tier's report directory. */
  reports: string;
  /** The file route records are appended to (`appFetch`). */
  routes: string;
  pg: {
    host: string;
    port: number;
    database: string;
    /** The run's app role: what the app under test connects as. */
    appConnectionString: string;
    /** The run's owner role, owning every object the migrations made: the tests' arrange-and-assert seam. */
    ownerConnectionString: string;
  };
  oidc: {
    issuer: string;
    clientId: string;
    clientSecret: string;
    /** The realm's users by the name the project's realm export gives them. */
    users: Record<string, OidcUser>;
  };
  /** The warm server's base URL. */
  appUrl: string;
  playwrightBrowsersPath: string;
}

/** The value of `name`; missing or empty throws naming it. */
function required(name: string): string {
  const value = process.env[name];
  if (!value) {
    throw new Error(`${name} is not set: run the tests through \`testwalk\`, with a tier that needs the service it belongs to`);
  }
  return value;
}

/** The env contract, typed; each property reads its variables when it is read. */
export function services(): Services {
  return {
    get run() { return required('TESTWALK_TEST_RUN'); },
    get tier() { return required('TESTWALK_TEST_TIER'); },
    get reports() { return required('TESTWALK_TEST_REPORTS'); },
    get routes() { return required('TESTWALK_TEST_ROUTES'); },
    pg: {
      get host() { return required('TESTWALK_TEST_PG_HOST'); },
      get port() { return pgPort(); },
      get database() { return required('TESTWALK_TEST_PG_DATABASE'); },
      get appConnectionString() { return pgUrl('TESTWALK_TEST_PG_APP_USER', 'TESTWALK_TEST_PG_APP_PASSWORD'); },
      get ownerConnectionString() { return pgUrl('TESTWALK_TEST_PG_OWNER_USER', 'TESTWALK_TEST_PG_OWNER_PASSWORD'); },
    },
    oidc: {
      get issuer() { return required('TESTWALK_TEST_OIDC_ISSUER'); },
      get clientId() { return required('TESTWALK_TEST_OIDC_CLIENT_ID'); },
      get clientSecret() { return required('TESTWALK_TEST_OIDC_CLIENT_SECRET'); },
      get users() { return oidcUsers(); },
    },
    get appUrl() { return required('TESTWALK_TEST_APP_URL'); },
    get playwrightBrowsersPath() { return required('PLAYWRIGHT_BROWSERS_PATH'); },
  };
}

function pgPort(): number {
  const port = Number(required('TESTWALK_TEST_PG_PORT'));
  if (!Number.isInteger(port)) throw new Error('TESTWALK_TEST_PG_PORT is not a port number');
  return port;
}

// A postgres:// URL, as node-postgres and postgres.js take it; user and password percent-encoded.
function pgUrl(userVariable: string, passwordVariable: string): string {
  const user = encodeURIComponent(required(userVariable));
  const password = encodeURIComponent(required(passwordVariable));
  const database = encodeURIComponent(required('TESTWALK_TEST_PG_DATABASE'));
  return `postgres://${user}:${password}@${required('TESTWALK_TEST_PG_HOST')}:${pgPort()}/${database}`;
}

function oidcUsers(): Record<string, OidcUser> {
  const shape = 'not {name: {username, password, subject}}';
  let parsed: unknown;
  try {
    parsed = JSON.parse(required('TESTWALK_TEST_OIDC_USERS'));
  } catch (e) {
    throw new Error(`TESTWALK_TEST_OIDC_USERS is ${shape}: ${(e as Error).message}`);
  }
  if (typeof parsed !== 'object' || parsed === null) throw new Error(`TESTWALK_TEST_OIDC_USERS is ${shape}`);
  for (const [name, user] of Object.entries(parsed)) {
    const u = user as Partial<Record<keyof OidcUser, unknown>> | null;
    if (typeof u?.username !== 'string' || typeof u.password !== 'string' || typeof u.subject !== 'string') {
      throw new Error(`TESTWALK_TEST_OIDC_USERS user '${name}' is not {username, password, subject}`);
    }
  }
  return parsed as Record<string, OidcUser>;
}

// The running test's name as the tier's JUnit report spells it, or null outside a test (Vitest's
// beforeAll; Playwright's test.info() in a beforeAll names the group's first test, so its requests
// count to that test). The runner modules are imported by a variable specifier, so a project with
// only one of them type-checks and loads; each is the instance the runner already holds.
type VitestModule = { expect: { getState(): { currentTestName?: string } } };
type PlaywrightModule = { test: { info(): { titlePath: string[] } } };
const vitestName = 'vitest';
const playwrightName = '@playwright/test';

async function currentTestName(): Promise<string | null> {
  if (process.env.VITEST) {
    const { expect } = (await import(vitestName)) as VitestModule;
    return expect.getState().currentTestName ?? null;
  }
  if (process.env.TEST_WORKER_INDEX !== undefined) {
    const { test } = (await import(playwrightName)) as PlaywrightModule;
    return test.info().titlePath.slice(1).join(' › '); // less the file, which Playwright's JUnit testcase name omits
  }
  return null;
}

/**
 * `fetch`, with a relative URL resolved against `TESTWALK_TEST_APP_URL`, appending one route record
 * per request to `TESTWALK_TEST_ROUTES`: `{"test","method","path","ms"}`, the running test's name
 * (null outside a test), the method, the path without its query and still raw (the runner turns ids
 * into `{id}`), and the milliseconds until the response's headers arrived. When the test host answers
 * with its query counts (the `x-testwalk-query-cost` header, one JSON object), their fields join the
 * record as they came. Each record is one O_APPEND write, so parallel workers sharing the file never
 * interleave a line.
 */
export async function appFetch(input: string | URL | Request, init?: RequestInit): Promise<Response> {
  const routes = required('TESTWALK_TEST_ROUTES');
  const url = input instanceof Request ? new URL(input.url) : new URL(input, required('TESTWALK_TEST_APP_URL'));
  const method = (init?.method ?? (input instanceof Request ? input.method : 'GET')).toUpperCase();
  const test = await currentTestName();
  const started = performance.now();
  const response = await fetch(input instanceof Request ? input : url, init);
  const ms = Math.round((performance.now() - started) * 1000) / 1000;
  // The header's earlier name is read too: a test host written for it still reports its counts.
  const counts = response.headers.get('x-testwalk-query-cost') ?? response.headers.get('x-worktrack-query-cost');
  appendFileSync(routes, JSON.stringify({ test, method, path: url.pathname, ms, ...(counts ? JSON.parse(counts) : {}) }) + '\n');
  return response;
}

type VitestReporter = Extract<NonNullable<NonNullable<ViteUserConfig['test']>['reporters']>, unknown[]>[number];

/** `config` with Vitest's JUnit reporter writing into the tier's report directory, beside its own reporters (`default` when it names none). */
export function vitestConfig(config: ViteUserConfig = {}): ViteUserConfig {
  const own = config.test?.reporters ?? 'default';
  const reporters: VitestReporter[] = Array.isArray(own) ? own : [own];
  return {
    ...config,
    test: {
      ...config.test,
      reporters: [...reporters, ['junit', { outputFile: join(required('TESTWALK_TEST_REPORTS'), 'vitest.xml') }]],
    },
  };
}

/**
 * `config` against the warm server: its base URL, Playwright's JUnit reporter into the tier's report
 * directory beside the project's own reporters (`list` when it names none), and no retries, since a
 * test that passes on a retry is a flaky test the verdict must see. Browsers come from the
 * `PLAYWRIGHT_BROWSERS_PATH` the runner set up; nothing here installs one.
 */
export function playwrightConfig(config: PlaywrightTestConfig = {}): PlaywrightTestConfig {
  required('PLAYWRIGHT_BROWSERS_PATH');
  const own = config.reporter ?? 'list';
  const reporters = typeof own === 'string' ? [[own] as [string]] : own;
  return {
    ...config,
    retries: 0,
    use: { ...config.use, baseURL: required('TESTWALK_TEST_APP_URL') },
    reporter: [...reporters, ['junit', { outputFile: join(required('TESTWALK_TEST_REPORTS'), 'playwright.xml') }]],
  };
}
