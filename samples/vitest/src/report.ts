import { add } from './calc';

export const total = (...xs: number[]): number => xs.reduce(add, 0);
