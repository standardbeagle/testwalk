// The support inbox's side panel: the customer whose conversation the agent has open, loaded from the API.
// The panel's header shows the selected customer's name from the inbox; everything under it (plan, open
// tickets, notes) comes from this hook.
import { useEffect, useState } from 'react';

export interface Customer {
  id: string;
  name: string;
  plan: string;
  openTickets: number;
}

export interface CustomerState {
  status: 'loading' | 'ready' | 'error';
  customer?: Customer;
}

export function useCustomer(id: string): CustomerState {
  const [state, setState] = useState<CustomerState>({ status: 'loading' });
  useEffect(() => {
    const controller = new AbortController();
    // Keep the last customer on screen while the next one loads, so the panel does not flash empty.
    setState((s) => ({ ...s, status: 'loading' }));
    fetch(`/api/customers/${encodeURIComponent(id)}`)
      .then((r) => {
        if (!r.ok) throw new Error(`customer ${id}: HTTP ${r.status}`);
        return r.json() as Promise<Customer>;
      })
      .then((customer) => setState({ status: 'ready', customer }))
      .catch((e) => {
        if (e?.name !== 'AbortError') setState((s) => ({ ...s, status: 'error' }));
      });
    return () => controller.abort();
  }, [id]);
  return state;
}
