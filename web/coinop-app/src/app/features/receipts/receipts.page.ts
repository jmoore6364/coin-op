import { Component, effect, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { Api } from '../../api/api';
import { listReceipts } from '../../api/fn/documents/list-receipts';
import { uploadReceipt } from '../../api/fn/documents/upload-receipt';
import { ReceiptResponse } from '../../api/models/receipt-response';
import { NAV } from '../../core/nav';
import { SessionStore } from '../../core/session.store';
import { formatSize, formatUploaded, precheck, RECEIPT_ACCEPT, receiptKind } from './receipts';

/**
 * Receipts: upload a receipt photo or PDF for the selected player, from the browser or a phone's camera,
 * and see that player's receipts. One player at a time, like Coins.
 */
@Component({
  selector: 'co-receipts-page',
  imports: [RouterLink],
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

  protected readonly receipts = signal<ReceiptResponse[]>([]);
  protected readonly loading = signal(false);
  protected readonly error = signal<string | null>(null);
  /** The file being sent, if any. */
  protected readonly uploading = signal<string | null>(null);
  protected readonly uploadError = signal<string | null>(null);
  /** The names uploaded last time, for the confirmation line. */
  protected readonly uploaded = signal<string[]>([]);

  constructor() {
    effect(() => {
      const entity = this.session.activeEntity();
      this.uploadError.set(null);
      this.uploaded.set([]);
      if (entity) void this.load(entity.id);
    });
  }

  private async load(entityId: string): Promise<void> {
    this.loading.set(true);
    this.error.set(null);
    try {
      this.receipts.set(await this.api.invoke(listReceipts, { entityId }));
    } catch {
      this.error.set('Could not load receipts.');
    } finally {
      this.loading.set(false);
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
