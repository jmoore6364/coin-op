import { SubscriptionResponse } from '../../api/models/subscription-response';
import { TransactionResponse } from '../../api/models/transaction-response';

/** A charge (money out) can be linked to a subscription; money in can't. */
export function canLinkSubscription(t: TransactionResponse): boolean {
  return t.amountCents < 0;
}

/** The subscriptions a charge can be linked to: that player's active ones, by vendor. */
export function linkableSubscriptions(subscriptions: SubscriptionResponse[], entityId: string): SubscriptionResponse[] {
  return subscriptions
    .filter((s) => s.entityId === entityId && s.status === 'Active')
    .sort((a, b) => a.vendor.localeCompare(b.vendor, undefined, { sensitivity: 'base' }));
}

/** How a subscription is named in a picker or on a row: vendor, then plan if it has one. */
export function subscriptionName(s: SubscriptionResponse): string {
  return s.plan ? `${s.vendor} · ${s.plan}` : s.vendor;
}

/** The name of the subscription a charge is linked to, even a cancelled one; null when not linked. */
export function linkedName(subscriptions: SubscriptionResponse[], t: TransactionResponse): string | null {
  const id = t.subscriptionId;
  if (!id) return null;
  const s = subscriptions.find((x) => x.id === id);
  return s ? subscriptionName(s) : 'a subscription';
}
