// The adapter between models/use-customer.kdl and the hook. The kit renders useCustomer, holds every fetch it
// makes as request rN until the scenario answers it, and plays each order the model names.
import { vi } from 'vitest';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import { defineHookDriver, hookModel } from '../test/statewalk-react-hooks/src/index.ts';
import { useCustomer, type CustomerState } from '../src/use-customer';

// The hook's state updates go through the kit's tracked React hooks, so it can count those after unmount.
vi.mock('react', async (importOriginal) =>
  (await import('../test/statewalk-react-hooks/src/react-instrument.ts')).instrumentReact(await importOriginal()));

// The API's answer to a fetch: the customer its URL names, tagged with the request's number.
function customerFor(req: { n: number; args: readonly unknown[] }) {
  const id = decodeURIComponent(String(req.args[0]).split('/').pop()!);
  return { id, name: id, plan: 'team', openTickets: 0, request: req.n };
}

hookModel(
  defineHookDriver<{ id: string }, CustomerState>({
    name: 'use-customer',
    setup: (kit) => kit.installFetch({ respond: customerFor }), // every fetch is request rN, held until answered
    hook: ({ id }) => useCustomer(id),
    props: (_args, prev) => ({ id: prev ? 'bob' : 'alice' }), // open on alice, then select bob
    observe: ({ phase, result }) => {
      const request = (result?.customer as { request?: number } | undefined)?.request;
      return {
        state: phase,
        shown: request ?? null,
        fields: {
          shown: request ? `r${request}` : 'none',
          loading: result?.status === 'loading' ? 1 : 0,
          failed: result?.status === 'error' ? 1 : 0,
        },
      };
    },
  }),
  { model: join(dirname(fileURLToPath(import.meta.url)), 'use-customer.kdl') },
);
