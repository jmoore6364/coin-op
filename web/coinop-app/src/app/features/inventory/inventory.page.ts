import { Component, effect, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { Api } from '../../api/api';
import { deleteVaultDocument } from '../../api/fn/documents/delete-vault-document';
import { listVaultDocuments } from '../../api/fn/documents/list-vault-documents';
import { uploadVaultDocument } from '../../api/fn/documents/upload-vault-document';
import { uploadVaultDocumentVersion } from '../../api/fn/documents/upload-vault-document-version';
import { VaultDocumentResponse } from '../../api/models/vault-document-response';
import { VaultDocumentType } from '../../api/models/vault-document-type';
import { LatestRequest } from '../../core/latest';
import { NAV } from '../../core/nav';
import { SessionStore } from '../../core/session.store';
import { formatDay, today } from '../lives/money';
import { formatSize, formatUploaded } from '../receipts/receipts';
import { EXPIRY_LABEL, expiryPill, expiryState, fileKind, precheckDocument, TYPE_LABEL, VAULT_ACCEPT, VAULT_TYPES } from './inventory';

/**
 * Inventory (Documents, #25): the document vault of the selected player. Each document has a type, a title and an optional
 * expiry date; uploading a new file to it adds a version, and the latest is the one downloaded. Files are encrypted at rest by
 * the API. One player at a time, like Coins and Receipts.
 */
@Component({
  selector: 'co-inventory-page',
  imports: [ReactiveFormsModule],
  templateUrl: './inventory.page.html',
})
export class InventoryPage {
  private readonly api = inject(Api);
  private readonly fb = inject(FormBuilder);
  protected readonly session = inject(SessionStore);

  protected readonly item = NAV.find((n) => n.path === 'inventory')!;
  protected readonly accept = VAULT_ACCEPT;
  protected readonly types = VAULT_TYPES;
  protected readonly typeLabel = TYPE_LABEL;
  protected readonly expiryLabel = EXPIRY_LABEL;
  protected readonly expiryPill = expiryPill;
  protected readonly fileKind = fileKind;
  protected readonly formatDay = formatDay;
  protected readonly formatSize = formatSize;
  protected readonly formatUploaded = formatUploaded;

  protected readonly documents = signal<VaultDocumentResponse[]>([]);
  /** True until the player's first list arrives, so the count is never read from an empty list. */
  protected readonly loading = signal(true);
  protected readonly error = signal<string | null>(null);

  protected readonly form = this.fb.nonNullable.group({
    type: ['' as VaultDocumentType | '', Validators.required],
    title: ['', Validators.maxLength(120)],
    expiresOn: [''],
  });
  /** The file picked for a new document. */
  protected readonly file = signal<File | null>(null);
  protected readonly uploading = signal(false);
  protected readonly uploadError = signal<string | null>(null);
  /** The title of the document uploaded last, for the confirmation line. */
  protected readonly uploaded = signal<string | null>(null);

  /** The document getting a new version, its file and an optional new expiry date. */
  protected readonly versionFor = signal<string | null>(null);
  protected readonly versionFile = signal<File | null>(null);
  protected readonly versionExpiry = signal('');
  protected readonly versionError = signal<string | null>(null);
  /** The document whose older versions are shown. */
  protected readonly showingVersions = signal<string | null>(null);
  /** The document waiting for "Yes, delete". */
  protected readonly confirmingDelete = signal<string | null>(null);
  protected readonly rowError = signal<string | null>(null);
  protected readonly busy = signal(false);

  constructor() {
    effect(() => {
      const entity = this.session.activeEntity();
      this.uploadError.set(null);
      this.uploaded.set(null);
      this.closeRowForms();
      if (entity) void this.load(entity.id, true);
    });
  }

  /** Drops documents for a player that is no longer selected, or an older reload. */
  private readonly documentsLoad = new LatestRequest();

  /** fresh: another player's list is on screen, so clear it while this one loads. */
  private async load(entityId: string, fresh = false): Promise<void> {
    const isCurrent = this.documentsLoad.start();
    if (fresh) this.documents.set([]);
    this.loading.set(true);
    this.error.set(null);
    try {
      const list = await this.api.invoke(listVaultDocuments, { entityId });
      if (isCurrent()) this.documents.set(list);
    } catch {
      if (isCurrent()) this.error.set('Could not load documents.');
    } finally {
      if (isCurrent()) this.loading.set(false);
    }
  }

  protected expiry(d: VaultDocumentResponse) {
    return expiryState(d.expiresOn, today());
  }

  protected pick(event: Event, into: (file: File | null) => void): void {
    const input = event.target as HTMLInputElement;
    into(input.files?.[0] ?? null);
  }

  protected readonly pickFile = (file: File | null) => this.file.set(file);
  protected readonly pickVersionFile = (file: File | null) => this.versionFile.set(file);

  /** Sends the picked file as a new document of the selected player, then reloads the list. */
  protected async upload(fileInput: HTMLInputElement): Promise<void> {
    const entity = this.session.activeEntity();
    if (!entity || this.uploading()) return;
    this.uploaded.set(null);
    this.form.markAllAsTouched();
    const { type, title, expiresOn } = this.form.getRawValue();
    const problem = !type ? 'Choose a document type.' : this.form.controls.title.invalid ? 'Keep the title to 120 characters.' : precheckDocument(this.file());
    if (problem) {
      this.uploadError.set(problem);
      return;
    }

    this.uploading.set(true);
    this.uploadError.set(null);
    try {
      const saved = await this.api.invoke(uploadVaultDocument, {
        entityId: entity.id,
        body: { file: this.file()!, type: type as VaultDocumentType, title: title.trim() || undefined, expiresOn: expiresOn || undefined },
      });
      this.uploaded.set(saved.title);
      this.form.reset({ type: '', title: '', expiresOn: '' });
      this.file.set(null);
      fileInput.value = '';
    } catch (e) {
      this.uploadError.set(problemText(e, 'The upload failed. Try again.'));
      return;
    } finally {
      this.uploading.set(false);
    }
    if (this.session.activeEntity()?.id === entity.id) await this.load(entity.id);
  }

  protected startVersion(d: VaultDocumentResponse): void {
    this.closeRowForms();
    this.versionFor.set(d.id);
  }

  protected toggleVersions(d: VaultDocumentResponse): void {
    this.showingVersions.update((id) => (id === d.id ? null : d.id));
  }

  /** Sends a new file for the document: it becomes the current version. */
  protected async uploadVersion(d: VaultDocumentResponse): Promise<void> {
    const problem = precheckDocument(this.versionFile());
    if (problem) {
      this.versionError.set(problem);
      return;
    }
    if (this.busy()) return;
    this.busy.set(true);
    this.versionError.set(null);
    try {
      const saved = await this.api.invoke(uploadVaultDocumentVersion, {
        id: d.id,
        entityId: d.entityId,
        body: { file: this.versionFile()!, expiresOn: this.versionExpiry() || undefined },
      });
      this.documents.update((list) => list.map((x) => (x.id === saved.id ? saved : x)));
      this.closeRowForms();
    } catch (e) {
      this.versionError.set(problemText(e, 'The upload failed. Try again.'));
    } finally {
      this.busy.set(false);
    }
  }

  protected async remove(d: VaultDocumentResponse): Promise<void> {
    if (this.busy()) return;
    this.busy.set(true);
    this.rowError.set(null);
    try {
      await this.api.invoke(deleteVaultDocument, { id: d.id, entityId: d.entityId });
      this.documents.update((list) => list.filter((x) => x.id !== d.id));
      this.confirmingDelete.set(null);
    } catch (e) {
      this.rowError.set(problemText(e, 'Could not delete it. Try again.'));
    } finally {
      this.busy.set(false);
    }
  }

  protected closeRowForms(): void {
    this.versionFor.set(null);
    this.versionFile.set(null);
    this.versionExpiry.set('');
    this.versionError.set(null);
    this.confirmingDelete.set(null);
    this.rowError.set(null);
  }
}

function problemText(e: unknown, fallback: string): string {
  const err = (e as { error?: { title?: string; errors?: Record<string, string[]> } }).error;
  const first = err?.errors ? Object.values(err.errors)[0]?.[0] : undefined;
  return first ?? err?.title ?? fallback;
}
