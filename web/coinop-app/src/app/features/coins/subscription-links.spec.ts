import { SubscriptionResponse } from '../../api/models/subscription-response';
import { TransactionResponse } from '../../api/models/transaction-response';
import { canLinkSubscription, linkableSubscriptions, linkedName, subscriptionName } from './subscription-links';

function sub(patch: Partial<SubscriptionResponse>): SubscriptionResponse {
  return {
    id: 's',
    entityId: 'acme',
    vendor: 'Sample Software Co',
    plan: null,
    priceCents: 2000,
    currency: 'USD',
    billingCycle: 'Monthly',
    monthlyCostCents: 2000,
    nextBillDate: '2027-07-03',
    lastUsedOn: null,
    lastBilledOn: null,
    status: 'Active',
    cancelledAt: null,
    reviewedOn: null,
    drained: false,
    drainsOn: null,
    ...patch,
  };
}

function tx(patch: Partial<TransactionResponse>): TransactionResponse {
  return {
    id: 't',
    accountId: 'a',
    accountName: 'Everyday card',
    accountLast4: '1234',
    entityId: 'acme',
    homeEntityId: 'acme',
    postedOn: '2027-05-03',
    period: '2027-05',
    description: 'Sample Software Co',
    amountCents: -2000,
    lines: [],
    ...patch,
  } as TransactionResponse;
}

describe('subscription links', () => {
  it('only links charges', () => {
    expect(canLinkSubscription(tx({ amountCents: -1 }))).toBe(true);
    expect(canLinkSubscription(tx({ amountCents: 0 }))).toBe(false);
    expect(canLinkSubscription(tx({ amountCents: 500 }))).toBe(false);
  });

  it("offers only the player's active subscriptions, by vendor", () => {
    const list = [
      sub({ id: '1', vendor: 'zeta' }),
      sub({ id: '2', vendor: 'Alpha' }),
      sub({ id: '3', vendor: 'Beta', status: 'Cancelled' }),
      sub({ id: '4', vendor: 'Gamma', entityId: 'personal' }),
    ];
    expect(linkableSubscriptions(list, 'acme').map((s) => s.id)).toEqual(['2', '1']);
    expect(linkableSubscriptions(list, 'personal').map((s) => s.id)).toEqual(['4']);
  });

  it('names a subscription with its plan', () => {
    expect(subscriptionName(sub({}))).toBe('Sample Software Co');
    expect(subscriptionName(sub({ plan: 'Team' }))).toBe('Sample Software Co · Team');
  });

  it('names the linked subscription, cancelled or not', () => {
    const list = [sub({ id: '1', vendor: 'Alpha', status: 'Cancelled' })];
    expect(linkedName(list, tx({ subscriptionId: null }))).toBeNull();
    expect(linkedName(list, tx({ subscriptionId: '1' }))).toBe('Alpha');
    expect(linkedName(list, tx({ subscriptionId: 'gone' }))).toBe('a subscription');
  });
});
