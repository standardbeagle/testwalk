import { StrictMode, useState } from 'react';
import { createRoot } from 'react-dom/client';
import { OrderCard } from './OrderCard';
import type { Role, Status, Verb } from './orderActions';

function App() {
  const [role, setRole] = useState<Role>('customer');
  const [order, setOrder] = useState<{ id: number; status: Status } | null>(null);
  const call = async (path: string) => {
    const response = await fetch(path, { method: 'POST', headers: { 'X-Role': role, 'X-Actor': role } });
    if (response.ok) setOrder(await response.json());
  };
  return (
    <main>
      <label>Role <select value={role} onChange={(e) => setRole(e.target.value as Role)}><option>customer</option><option>manager</option></select></label>
      {order ? <OrderCard {...order} role={role} onAct={(verb: Verb) => call(`/orders/${order.id}/${verb}`)} />
        : <button type="button" onClick={() => call('/orders')}>Draft order</button>}
    </main>
  );
}

createRoot(document.getElementById('root')!).render(<StrictMode><App /></StrictMode>);
