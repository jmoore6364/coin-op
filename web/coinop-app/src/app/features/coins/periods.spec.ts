import { AccountPeriodResponse } from '../../api/models/account-period-response';
import { balanceToInput, canReconcile, needsOpening, parseBalance, STATUS_LABEL } from './periods';

function period(patch: Partial<AccountPeriodResponse>): AccountPeriodResponse {
  return {
    accountId: 'a',
    period: '2026-03',
    rowCount: 3,
    openingCents: 1000,
    openingEntered: true,
    activityCents: 500,
    closingCents: 1500,
    statementEndingCents: null,
    differenceCents: null,
    status: 'Open',
    reconciledAt: null,
    closedAt: null,
    reopenReason: null,
    ...patch,
  };
}

describe('period helpers', () => {
  it('reads balances, negative ones too', () => {
    expect(parseBalance('1,234.56')).toBe(123456);
    expect(parseBalance('-25')).toBe(-2500);
    expect(parseBalance(' -$3.10 ')).toBe(-310);
    expect(parseBalance('$-3.10')).toBe(-310);
    expect(parseBalance('-0')).toBe(0);
    expect(parseBalance('')).toBeNull();
    expect(parseBalance('12.345')).toBeNull();
    expect(parseBalance('--5')).toBeNull();
  });

  it('writes balances back with their sign', () => {
    expect(balanceToInput(-1999)).toBe('-19.99');
    expect(balanceToInput(500)).toBe('5.00');
    expect(balanceToInput(null)).toBe('');
  });

  it('offers reconcile only when the month adds up and is not marked yet', () => {
    expect(canReconcile(period({ status: 'OutOfBalance', statementEndingCents: 1500, differenceCents: 0 }))).toBe(true);
    expect(canReconcile(period({ status: 'OutOfBalance', statementEndingCents: 1400, differenceCents: -100 }))).toBe(false);
    expect(canReconcile(period({ status: 'Reconciled', statementEndingCents: 1500, differenceCents: 0 }))).toBe(false);
    expect(canReconcile(period({ status: 'Open' }))).toBe(false);
  });

  it('asks for an opening balance only when there is none', () => {
    expect(needsOpening(period({ openingCents: null, closingCents: null }))).toBe(true);
    expect(needsOpening(period({ openingEntered: false }))).toBe(false);
  });

  it('labels every status both ways', () => {
    expect(STATUS_LABEL.Closed.plain).toBe('Closed');
    expect(STATUS_LABEL.OutOfBalance.arcade).toBe('TILT');
  });
});
