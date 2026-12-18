import { afterEach, describe, expect, it, vi } from 'vitest';
import { renderHook, waitFor } from '@testing-library/react';
import { useCustomer, type Customer } from './use-customer';

const customers: Record<string, Customer> = {
  alice: { id: 'alice', name: 'Alice Moreau', plan: 'team', openTickets: 2 },
  bob: { id: 'bob', name: 'Bob Okafor', plan: 'free', openTickets: 0 },
};

function api(status = 200) {
  return vi.fn(async (url: string) => {
    const id = decodeURIComponent(url.split('/').pop()!);
    return new Response(JSON.stringify(customers[id]), { status });
  });
}

afterEach(() => vi.unstubAllGlobals());

describe('useCustomer', () => {
  it('loads the selected customer', async () => {
    vi.stubGlobal('fetch', api());
    const { result } = renderHook(() => useCustomer('alice'));
    expect(result.current.status).toBe('loading');
    await waitFor(() => expect(result.current.status).toBe('ready'));
    expect(result.current.customer?.name).toBe('Alice Moreau');
  });

  it('loads the next customer when the selection changes', async () => {
    vi.stubGlobal('fetch', api());
    const { result, rerender } = renderHook(({ id }) => useCustomer(id), { initialProps: { id: 'alice' } });
    await waitFor(() => expect(result.current.customer?.id).toBe('alice'));
    rerender({ id: 'bob' });
    await waitFor(() => expect(result.current.customer?.id).toBe('bob'));
    expect(result.current.status).toBe('ready');
  });

  it('keeps the last customer on screen while the next one loads', async () => {
    vi.stubGlobal('fetch', api());
    const { result, rerender } = renderHook(({ id }) => useCustomer(id), { initialProps: { id: 'alice' } });
    await waitFor(() => expect(result.current.status).toBe('ready'));
    rerender({ id: 'bob' });
    expect(result.current).toMatchObject({ status: 'loading', customer: { id: 'alice' } });
  });

  it('reports an error when the API fails', async () => {
    vi.stubGlobal('fetch', api(500));
    const { result } = renderHook(() => useCustomer('alice'));
    await waitFor(() => expect(result.current.status).toBe('error'));
  });
});
