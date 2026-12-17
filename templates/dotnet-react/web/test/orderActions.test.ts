import { describe, expect, it } from 'vitest';
import { actionsFor } from '../src/orderActions';

describe('actionsFor', () => {
  it('offers a customer submit and cancel on a draft', () => expect(actionsFor('draft', 'customer')).toEqual(['submit', 'cancel']));
  it('offers a manager approve and reject on a submitted order', () => expect(actionsFor('submitted', 'manager')).toEqual(['approve', 'reject']));
  it('offers nothing on a finished order', () => {
    expect(actionsFor('approved', 'customer')).toEqual([]);
    expect(actionsFor('cancelled', 'manager')).toEqual([]);
  });
});
