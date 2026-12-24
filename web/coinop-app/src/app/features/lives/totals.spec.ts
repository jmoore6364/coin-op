import { EntityResponse } from '../../api/models/entity-response';
import { SubscriptionResponse } from '../../api/models/subscription-response';
import { monthlyByEntity } from './totals';

const business: EntityResponse = { id: 'b', kind: 'Business', name: 'Acme LLC', playerLabel: '1P' };
const personal: EntityResponse = { id: 'p', kind: 'Personal', name: 'Personal', playerLabel: '2P' };

function sub(entityId: string, monthlyCostCents: number, status: 'Active' | 'Cancelled' = 'Active'): SubscriptionResponse {
  return { id: `${entityId}-${monthlyCostCents}`, entityId, monthlyCostCents, status } as SubscriptionResponse;
}

describe('monthlyByEntity', () => {
  it('totals each entity on its own and skips cancelled ones', () => {
    const totals = monthlyByEntity([business, personal], [
      sub('b', 1500),
      sub('p', 999),
      sub('b', 500),
      sub('p', 2000, 'Cancelled'),
    ]);

    expect(totals.map((t) => [t.entity.id, t.monthlyCents])).toEqual([
      ['b', 2000],
      ['p', 999],
    ]);
  });

  it('lists an entity with nothing as zero', () => {
    expect(monthlyByEntity([business, personal], [sub('b', 100)])[1].monthlyCents).toBe(0);
  });
});
