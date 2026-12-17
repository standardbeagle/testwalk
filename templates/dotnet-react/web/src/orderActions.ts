// Which controls a screen offers for an order: the UI's half of models/order.kdl. A control the model would refuse
// for the role in that state is not offered; the API still refuses it (R2-R5), so a stale screen cannot break a rule.
export type Status = 'draft' | 'submitted' | 'approved' | 'rejected' | 'cancelled';
export type Role = 'customer' | 'manager';

// The accessible name of each control is the contract's: a model driver over the UI finds the button by it.
export const labels = {
  submit: 'Submit order',
  approve: 'Approve order',
  reject: 'Reject order',
  revise: 'Revise order',
  cancel: 'Cancel order',
} as const;
export type Verb = keyof typeof labels;

const moves: Record<Verb, { role: Role; from: Status[] }> = {
  submit: { role: 'customer', from: ['draft'] },
  approve: { role: 'manager', from: ['submitted'] },
  reject: { role: 'manager', from: ['submitted'] },
  revise: { role: 'customer', from: ['rejected'] },
  cancel: { role: 'customer', from: ['draft', 'rejected'] },
};

export function actionsFor(status: Status, role: Role): Verb[] {
  return (Object.keys(moves) as Verb[]).filter((verb) => moves[verb].role === role && moves[verb].from.includes(status));
}
