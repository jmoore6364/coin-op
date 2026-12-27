import { Component, computed, DestroyRef, effect, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Api } from '../../api/api';
import { confirmReceipt } from '../../api/fn/documents/confirm-receipt';
import { listReceipts } from '../../api/fn/documents/list-receipts';
import { readReceiptAgain } from '../../api/fn/documents/read-receipt-again';
import { uploadReceipt } from '../../api/fn/documents/upload-receipt';
import { unmatchReceipt } from '../../api/fn/ledger/unmatch-receipt';
import { ReceiptResponse } from '../../api/models/receipt-response';
import { NAV } from '../../core/nav';
import { LatestRequest } from '../../core/latest';
import { SessionStore } from '../../core/session.store';
import { formatDay } from '../lives/money';
import { markMatched, markUnmatched, matchedLabel } from './matching';
import { MatchChange, ReceiptMatches } from './receipt-matches';
import {
  checkDraft,
  draftFrom,
  formatConfidence,
  formatSize,
  formatTotal,
  formatUploaded,
  inReviewQueue,
  precheck,
  RECEIPT_ACCEPT,
  ReceiptDraft,
  receiptKind,
  STATUS_LABEL,
  statusPill,
} from './receipts';

/** While a receipt is being read, the list is checked again this often. */
const READING_POLL_MS = 3000;

/**
 * Receipts: upload a receipt photo or PDF for the selected player, from the browser or a phone's camera,
 * and see that player's receipts. One player at a time, like Coins. The intake worker reads each one (#19);
 * read receipts wait in the review queue until the owner confirms or corrects merchant, date and total.
 */
@Component({
  selector: 'co-receipts-page',
  imports: [RouterLink, ReceiptMatches],
  templateUrl: './receipts.page.html',
})
export class ReceiptsPage {
  private readonly api = inject(Api);
  protected readonly session = inject(SessionStore);

  protected readonly item = NAV.find((n) => n.path === 'receipts')!;
  protected readonly accept = RECEIPT_ACCEPT;
  protected readonly receiptKind = receiptKind;
  protected readonly formatSize = formatSize;
  protected readonly formatUploaded = formatUploaded;
  protected readonly formatDay = formatDay;
  protected readonly formatTotal = formatTotal;
  protected readonly formatConfidence = formatConfidence;
  protected readonly statusLabel = STATUS_LABEL;
  protected readonly statusPill = statusPill;
  protected readonly matchedLabel = matchedLabel;

  protected readonly receipts = signal<ReceiptResponse[]>([]);
  protected readonly loading = signal(false);
  protected readonly error = signal<string | null>(null);
  /** The file being sent, if any. */
  protected readonly uploading = signal<string | null>(null);
  protected readonly uploadError = signal<string | null>(null);
  /** The names uploaded last time, for the confirmation line. */
  protected readonly uploaded = signal<string[]>([]);

  /** Waiting for the owner, oldest first: the order they came in. */
  protected readonly queue = computed(() =>
    this.receipts()
      .filter(inReviewQueue)
      .sort((a, b) => a.uploadedAt.localeCompare(b.uploadedAt)),
  );
  /** The receipt whose figures are being edited, and the form. */
  protected readonly reviewing = signal<string | null>(null);
  protected readonly draft = signal<ReceiptDraft>({ merchant: '', date: '', amount: '', currency: 'USD' });
  protected readonly reviewError = signal<string | null>(null);
  /** The receipt the error is about. */
  protected readonly errorFor = signal<string | null>(null);
  protected readonly busy = signal(false);

  /** Bumped whenever the to-do list of matches should be loaded again (#20). */
  protected readonly matchRefresh = signal(0);
  /** The matched receipt waiting for "Yes, unmatch". */
  protected readonly confirmingUnmatch = signal<string | null>(null);
  protected readonly unmatchError = signal<string | null>(null);

  private poll: ReturnType<typeof setTimeout> | null = null;

  constructor() {
    effect(() => {
      const entity = this.session.activeEntity();
      this.uploadError.set(null);
      this.uploaded.set([]);
      this.reviewing.set(null);
      if (entity) void this.load(entity.id);
    });
    inject(DestroyRef).onDestroy(() => this.stopPolling());
  }

  /** Drops receipts for a player that is no longer selected, or an older reload. */
  private readonly receiptsLoad = new LatestRequest();

  private async load(entityId: string, quiet = false): Promise<void> {
    const isCurrent = this.receiptsLoad.start();
    this.stopPolling();
    if (!quiet) this.loading.set(true);
    this.error.set(null);
    try {
      const list = await this.api.invoke(listReceipts, { entityId });
      if (!isCurrent() || this.session.activeEntity()?.id !== entityId) return;
      this.receipts.set(list);
      // Receipts still being read change on their own: look again shortly.
      if (list.some((r) => r.status === 'New')) this.poll = setTimeout(() => void this.load(entityId, true), READING_POLL_MS);
    } catch {
      if (isCurrent()) this.error.set('Could not load receipts.');
    } finally {
      if (isCurrent()) this.loading.set(false);
    }
  }

  private stopPolling(): void {
    if (this.poll) clearTimeout(this.poll);
    this.poll = null;
  }

  protected review(r: ReceiptResponse): void {
    this.reviewing.set(r.id);
    this.draft.set(draftFrom(r));
    this.reviewError.set(null);
  }

  protected edit(field: keyof ReceiptDraft, value: string): void {
    this.draft.update((d) => ({ ...d, [field]: value }));
  }

  /** Saves the owner's figures; the receipt leaves the review queue. */
  protected async confirm(r: ReceiptResponse): Promise<void> {
    this.errorFor.set(r.id);
    const checked = checkDraft(this.draft());
    if ('error' in checked) {
      this.reviewError.set(checked.error);
      return;
    }
    this.busy.set(true);
    this.reviewError.set(null);
    try {
      const saved = await this.api.invoke(confirmReceipt, { id: r.id, body: checked.request });
      this.receipts.update((list) => list.map((x) => (x.id === saved.id ? saved : x)));
      this.reviewing.set(null);
      this.matchRefresh.update((n) => n + 1);
    } catch (e) {
      this.reviewError.set(problemText(e, 'Could not save. Try again.'));
    } finally {
      this.busy.set(false);
    }
  }

  /** A receipt matched in the to-do list: shown matched straight away (Documents catches up a moment later). */
  protected onMatched(change: MatchChange): void {
    const t = change.transaction;
    this.receipts.update((list) => list.map((x) => (x.id !== change.receiptId ? x : t ? markMatched(x, t) : markUnmatched(x))));
  }

  /** Takes the receipt off its charge; both go back on the to-do list. */
  protected async unmatch(r: ReceiptResponse): Promise<void> {
    if (!r.matchedTransactionId || this.busy()) return;
    this.busy.set(true);
    this.unmatchError.set(null);
    try {
      await this.api.invoke(unmatchReceipt, { id: r.matchedTransactionId });
      this.receipts.update((list) => list.map((x) => (x.id === r.id ? markUnmatched(x) : x)));
      this.confirmingUnmatch.set(null);
      this.matchRefresh.update((n) => n + 1);
    } catch (e) {
      this.unmatchError.set(problemText(e, 'Could not unmatch it. Try again.'));
    } finally {
      this.busy.set(false);
    }
  }

  /** Sends the receipt to the reader again, for example after the API key was set up. */
  protected async readAgain(r: ReceiptResponse): Promise<void> {
    const entity = this.session.activeEntity();
    if (!entity) return;
    this.errorFor.set(r.id);
    this.busy.set(true);
    this.reviewError.set(null);
    try {
      await this.api.invoke(readReceiptAgain, { id: r.id });
      this.reviewing.set(null);
      await this.load(entity.id, true);
    } catch (e) {
      this.reviewError.set(problemText(e, 'Could not send it for reading. Try again.'));
    } finally {
      this.busy.set(false);
    }
  }

  /** Sends each picked file in turn, then reloads the list. Stops at the first refusal. */
  protected async upload(event: Event): Promise<void> {
    const input = event.target as HTMLInputElement;
    const files = Array.from(input.files ?? []);
    input.value = ''; // the same file can be picked again
    const entity = this.session.activeEntity();
    if (!entity || files.length === 0 || this.uploading()) return;

    this.uploadError.set(null);
    this.uploaded.set([]);
    const done: string[] = [];
    try {
      for (const file of files) {
        const problem = precheck(file);
        if (problem) {
          this.uploadError.set(`${file.name}: ${problem}`);
          break;
        }
        this.uploading.set(file.name);
        try {
          await this.api.invoke(uploadReceipt, { entityId: entity.id, body: { file } });
          done.push(file.name);
        } catch (e) {
          this.uploadError.set(`${file.name}: ${problemText(e, 'The upload failed. Try again.')}`);
          break;
        }
      }
    } finally {
      this.uploading.set(null);
      this.uploaded.set(done);
    }
    if (done.length > 0 && this.session.activeEntity()?.id === entity.id) await this.load(entity.id);
  }
}

function problemText(e: unknown, fallback: string): string {
  const err = (e as { error?: { title?: string; errors?: Record<string, string[]> } }).error;
  const first = err?.errors ? Object.values(err.errors)[0]?.[0] : undefined;
  return first ?? err?.title ?? fallback;
}
