/** Settings (#18): helpers for the Gmail pickup card. */
import { MailboxResponse } from '../../api/models/mailbox-response';
import { MailPickupResponse } from '../../api/models/mail-pickup-response';

export type MailboxState = 'not-set-up' | 'not-connected' | 'connected';

export function mailboxState(m: Pick<MailboxResponse, 'configured' | 'connected'>): MailboxState {
  if (m.connected) return 'connected';
  return m.configured ? 'not-connected' : 'not-set-up';
}

export const STATE_LABEL: Record<MailboxState, string> = {
  'not-set-up': 'Not set up',
  'not-connected': 'Not connected',
  connected: 'Connected',
};

/** What the sign-in came back with (?mailbox=… on the way back from Google), in words. */
export function signInOutcome(value: string | null): { text: string; good: boolean } | null {
  switch (value) {
    case 'connected':
      return { text: 'Gmail is connected.', good: true };
    case 'cancelled':
      return { text: 'Gmail was not connected: the sign-in was cancelled.', good: false };
    case 'failed':
      return { text: 'Gmail could not be connected. Try again.', good: false };
    default:
      return null;
  }
}

/** "Picked up 3 receipts from 2 messages", or that there was nothing new. */
export function pickupText(r: MailPickupResponse): string {
  if (r.messages === 0) return 'No new receipts.';
  const receipts = `${r.receipts} receipt${r.receipts === 1 ? '' : 's'}`;
  const messages = `${r.messages} message${r.messages === 1 ? '' : 's'}`;
  return `Picked up ${receipts} from ${messages}.`;
}

/** How often the pickup runs on its own. */
export function scheduleText(minutes: number): string {
  if (minutes <= 0) return 'Picks up only when you click Pick up now.';
  return minutes === 1 ? 'Picks up every minute.' : `Picks up every ${minutes} minutes.`;
}
