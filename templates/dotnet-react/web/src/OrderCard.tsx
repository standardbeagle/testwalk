import { actionsFor, labels, type Role, type Status, type Verb } from './orderActions';

export function OrderCard({ id, status, role, onAct }: { id: number; status: Status; role: Role; onAct: (verb: Verb) => void }) {
  return (
    <article aria-label={`Order ${id}`}>
      <p>Status: <strong>{status}</strong></p>
      {actionsFor(status, role).map((verb) => (
        <button key={verb} type="button" onClick={() => onAct(verb)}>{labels[verb]}</button>
      ))}
    </article>
  );
}
