import { mailboxState, pickupText, scheduleText, signInOutcome } from './settings';

describe('settings helpers', () => {
  it('says whether Gmail is set up and connected', () => {
    expect(mailboxState({ configured: false, connected: false })).toBe('not-set-up');
    expect(mailboxState({ configured: true, connected: false })).toBe('not-connected');
    expect(mailboxState({ configured: true, connected: true })).toBe('connected');
  });

  it('reads the sign-in outcome from the way back', () => {
    expect(signInOutcome('connected')).toEqual({ text: 'Gmail is connected.', good: true });
    expect(signInOutcome('cancelled')?.good).toBe(false);
    expect(signInOutcome('failed')?.text).toBe('Gmail could not be connected. Try again.');
    expect(signInOutcome(null)).toBeNull();
    expect(signInOutcome('<script>')).toBeNull();
  });

  it('describes a pickup', () => {
    expect(pickupText({ messages: 0, receipts: 0 })).toBe('No new receipts.');
    expect(pickupText({ messages: 1, receipts: 1 })).toBe('Picked up 1 receipt from 1 message.');
    expect(pickupText({ messages: 2, receipts: 3 })).toBe('Picked up 3 receipts from 2 messages.');
    expect(pickupText({ messages: 1, receipts: 0 })).toBe('Picked up 0 receipts from 1 message.');
  });

  it('describes the schedule', () => {
    expect(scheduleText(0)).toBe('Picks up only when you click Pick up now.');
    expect(scheduleText(1)).toBe('Picks up every minute.');
    expect(scheduleText(15)).toBe('Picks up every 15 minutes.');
  });
});
