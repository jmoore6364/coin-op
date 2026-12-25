import { TransferResponse } from '../../api/models/transfer-response';
import { mileageCents, otherEntityId, owedCents, parseMilesTenths, parseRate, rateOn, sideCents } from './transfers';

function transfer(patch: Partial<TransferResponse>): TransferResponse {
  return {
    id: 't1',
    kind: 'Reimbursement',
    on: '2031-06-04',
    businessEntityId: 'biz',
    personalEntityId: 'me',
    amountCents: 1000,
    businessCents: -1000,
    personalCents: 1000,
    miles: null,
    centsPerMile: null,
    memo: null,
    status: 'Owed',
    paidOn: null,
    sourceTransactionId: null,
    ...patch,
  };
}

describe('transfer helpers', () => {
  it('shows only the selected player side', () => {
    const t = transfer({});
    expect(sideCents(t, 'Business')).toBe(-1000);
    expect(sideCents(t, 'Personal')).toBe(1000);
    expect(otherEntityId(t, 'Business')).toBe('me');
    expect(otherEntityId(t, 'Personal')).toBe('biz');
  });

  it('adds up what is still owed on one side', () => {
    const list = [
      transfer({ id: 'a' }),
      transfer({ id: 'b', amountCents: 250, businessCents: -250, personalCents: 250 }),
      transfer({ id: 'c', status: 'Paid' }),
      transfer({ id: 'd', kind: 'OwnerContribution', status: 'Posted', businessCents: 9000, personalCents: -9000 }),
    ];
    expect(owedCents(list, 'Business')).toBe(-1250);
    expect(owedCents(list, 'Personal')).toBe(1250);
    expect(owedCents([], 'Personal')).toBe(0);
  });

  it('reads miles to one decimal place', () => {
    expect(parseMilesTenths('12.3')).toBe(123);
    expect(parseMilesTenths(' 10 ')).toBe(100);
    expect(parseMilesTenths('0')).toBeNull();
    expect(parseMilesTenths('1.25')).toBeNull();
    expect(parseMilesTenths('-4')).toBeNull();
    expect(parseMilesTenths('lots')).toBeNull();
    expect(parseMilesTenths('10001')).toBeNull();
  });

  it('works out mileage to the cent like the API', () => {
    expect(mileageCents(123, 75)).toBe(923);
    expect(mileageCents(100, 70)).toBe(700);
    expect(mileageCents(1, 67)).toBe(7);
  });

  it('picks the latest rate starting on or before the day', () => {
    const rates = [
      { from: '2030-01-01', centsPerMile: 70 },
      { from: '2031-01-01', centsPerMile: 72 },
    ];
    expect(rateOn(rates, '2029-12-31')).toBeNull();
    expect(rateOn(rates, '2030-06-01')?.centsPerMile).toBe(70);
    expect(rateOn(rates, '2031-01-01')?.centsPerMile).toBe(72);
  });

  it('reads a rate as whole cents per mile', () => {
    expect(parseRate('70')).toBe(70);
    expect(parseRate('0')).toBeNull();
    expect(parseRate('70.5')).toBeNull();
    expect(parseRate('1001')).toBeNull();
  });
});
