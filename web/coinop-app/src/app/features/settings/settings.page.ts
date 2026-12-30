import { Component, computed, inject, signal } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { Api } from '../../api/api';
import { connectMailbox } from '../../api/fn/documents/connect-mailbox';
import { disconnectMailbox } from '../../api/fn/documents/disconnect-mailbox';
import { getMailbox } from '../../api/fn/documents/get-mailbox';
import { pickUpMail } from '../../api/fn/documents/pick-up-mail';
import { MailboxResponse } from '../../api/models/mailbox-response';
import { TERMS } from '../../core/labels';
import { SessionStore } from '../../core/session.store';
import { formatUploaded } from '../receipts/receipts';
import { mailboxState, pickupText, scheduleText, signInOutcome, STATE_LABEL } from './settings';

/**
 * Settings: connect Gmail read-only so receipts under its Receipts label are picked up (#18). The sign-in
 * starts only when the owner clicks Connect; Google then sends the browser back here.
 */
@Component({
  selector: 'co-settings-page',
  templateUrl: './settings.page.html',
})
export class SettingsPage {
  private readonly api = inject(Api);
  private readonly router = inject(Router);
  protected readonly session = inject(SessionStore);

  protected readonly title = TERMS.settings;
  protected readonly stateLabel = STATE_LABEL;
  protected readonly scheduleText = scheduleText;
  protected readonly formatUploaded = formatUploaded;

  protected readonly mailbox = signal<MailboxResponse | null>(null);
  protected readonly error = signal<string | null>(null);
  protected readonly busy = signal<'connect' | 'pickup' | 'disconnect' | null>(null);
  protected readonly confirmingDisconnect = signal(false);
  protected readonly pickupResult = signal<string | null>(null);
  protected readonly outcome = signal(signInOutcome(inject(ActivatedRoute).snapshot.queryParamMap.get('mailbox')));

  protected readonly state = computed(() => {
    const m = this.mailbox();
    return m ? mailboxState(m) : null;
  });
  /** The player picked-up receipts are filed under, by name. */
  protected readonly filedUnder = computed(() => {
    const id = this.mailbox()?.entityId;
    return this.session.entities().find((e) => e.id === id)?.name ?? null;
  });

  constructor() {
    // The outcome is shown once; a reload does not show it again.
    if (this.outcome()) void this.router.navigate([], { queryParams: { mailbox: null }, queryParamsHandling: 'merge', replaceUrl: true });
    void this.load();
  }

  private async load(): Promise<void> {
    try {
      this.mailbox.set(await this.api.invoke(getMailbox));
      this.error.set(null);
    } catch {
      this.error.set('Could not load the settings.');
    }
  }

  /** Asks the API for Google's sign-in link and goes there. Only ever started by the Connect button. */
  protected async connect(): Promise<void> {
    const entity = this.session.activeEntity();
    if (!entity || this.busy()) return;
    this.busy.set('connect');
    this.error.set(null);
    this.outcome.set(null);
    try {
      const { authorizationUrl } = await this.api.invoke(connectMailbox, { entityId: entity.id });
      window.location.assign(authorizationUrl);
    } catch (e) {
      this.error.set(problemText(e, 'Could not start connecting Gmail.'));
      this.busy.set(null);
    }
  }

  protected async pickUp(): Promise<void> {
    if (this.busy()) return;
    this.busy.set('pickup');
    this.error.set(null);
    this.pickupResult.set(null);
    try {
      this.pickupResult.set(pickupText(await this.api.invoke(pickUpMail)));
    } catch (e) {
      this.error.set(problemText(e, 'The pickup failed. Try again.'));
    } finally {
      this.busy.set(null);
      await this.load();
    }
  }

  protected async disconnect(): Promise<void> {
    if (this.busy()) return;
    this.busy.set('disconnect');
    this.error.set(null);
    this.pickupResult.set(null);
    this.outcome.set(null);
    try {
      await this.api.invoke(disconnectMailbox);
    } catch (e) {
      this.error.set(problemText(e, 'Could not disconnect Gmail.'));
    } finally {
      this.confirmingDisconnect.set(false);
      this.busy.set(null);
      await this.load();
    }
  }
}

function problemText(e: unknown, fallback: string): string {
  const err = (e as { error?: { title?: string } | string }).error;
  if (typeof err === 'string') {
    try {
      return (JSON.parse(err) as { title?: string }).title ?? fallback;
    } catch {
      return fallback;
    }
  }
  return err?.title ?? fallback;
}
