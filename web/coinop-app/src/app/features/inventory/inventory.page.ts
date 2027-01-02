import { Component, computed, DestroyRef, effect, inject, signal } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { Api } from '../../api/api';
import { createVaultShareLink } from '../../api/fn/documents/create-vault-share-link';
import { deleteVaultDocument } from '../../api/fn/documents/delete-vault-document';
import { listVaultAudit } from '../../api/fn/documents/list-vault-audit';
import { listVaultShareLinks } from '../../api/fn/documents/list-vault-share-links';
import { setVaultDocumentExpiry } from '../../api/fn/documents/set-vault-document-expiry';
import { revokeVaultShareLink } from '../../api/fn/documents/revoke-vault-share-link';
import { listVaultDocuments } from '../../api/fn/documents/list-vault-documents';
import { pinVaultPowerUp } from '../../api/fn/documents/pin-vault-power-up';
import { readVaultDocumentAgain } from '../../api/fn/documents/read-vault-document-again';
import { unpinVaultPowerUp } from '../../api/fn/documents/unpin-vault-power-up';
import { uploadVaultDocument } from '../../api/fn/documents/upload-vault-document';
import { uploadVaultDocumentVersion } from '../../api/fn/documents/upload-vault-document-version';
import { VaultAuditEntryResponse } from '../../api/models/vault-audit-entry-response';
import { VaultDocumentResponse } from '../../api/models/vault-document-response';
import { VaultShareLinkResponse } from '../../api/models/vault-share-link-response';
import { VaultDocumentType } from '../../api/models/vault-document-type';
import { LatestRequest } from '../../core/latest';
import { NAV } from '../../core/nav';
import { SessionStore } from '../../core/session.store';
import { formatDay } from '../lives/money';
import { formatSize, formatUploaded } from '../receipts/receipts';
import {
  actorLabel,
  anyWaiting,
  applyPowerUps,
  AUDIT_LABEL,
  canReadAgain,
  confidenceLabel,
  DEFAULT_LINK_DAYS,
  EXPIRING_DAYS,
  expiryCounts,
  expiryLabel,
  expiryPill,
  fileKind,
  formatIntakeValue,
  filedSummary,
  hasReading,
  ID_LINK_HOURS,
  ID_NUMBER_IN_HOLDER,
  ID_NUMBER_IN_TITLE,
  INTAKE_LABEL,
  INTAKE_MASKED_NOTE,
  intakeFieldLabel,
  intakeKindLabel,
  intakePill,
  isIdType,
  LINK_STATE_LABEL,
  looksLikeIdNumber,
  MAX_HOLDER,
  linkStatePill,
  MAX_LINK_DAYS,
  MAX_POWER_UPS,
  needsRefresh,
  powerUpsOf,
  precheckDocument,
  precheckLinkDays,
  shareUrl,
  TYPE_LABEL,
  VAULT_ACCEPT,
  VAULT_TYPES,
  versionLabel,
} from './inventory';
import { PacketsPanel } from './packets.panel';

/** How often the list is looked at again while a document waits for the intake worker (#47). */
const READING_POLL_MS = 3000;

/**
 * Inventory (Documents, #25): the document vault of the selected player. Each document has a type, a title and an optional
 * expiry date; uploading a new file to it adds a version, and the latest is the one downloaded. Files are encrypted at rest by
 * the API. One player at a time, like Coins and Receipts.
 */
@Component({
  selector: 'co-inventory-page',
  imports: [ReactiveFormsModule, RouterLink, PacketsPanel],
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
  protected readonly expiryLabel = expiryLabel;
  protected readonly expiryPill = expiryPill;
  protected readonly needsRefresh = needsRefresh;
  protected readonly expiringDays = EXPIRING_DAYS;
  protected readonly fileKind = fileKind;
  protected readonly formatDay = formatDay;
  protected readonly formatSize = formatSize;
  protected readonly formatUploaded = formatUploaded;
  protected readonly auditLabel = AUDIT_LABEL;
  protected readonly actorLabel = actorLabel;
  protected readonly versionLabel = versionLabel;
  protected readonly linkStateLabel = LINK_STATE_LABEL;
  protected readonly linkStatePill = linkStatePill;
  protected readonly maxLinkDays = MAX_LINK_DAYS;
  protected readonly intakeLabel = INTAKE_LABEL;
  protected readonly intakePill = intakePill;
  protected readonly canReadAgain = canReadAgain;
  protected readonly hasReading = hasReading;
  protected readonly filedSummary = filedSummary;
  protected readonly intakeKindLabel = intakeKindLabel;
  protected readonly intakeFieldLabel = intakeFieldLabel;
  protected readonly formatIntakeValue = formatIntakeValue;
  protected readonly confidenceLabel = confidenceLabel;
  protected readonly maskedNote = INTAKE_MASKED_NOTE;

  protected readonly documents = signal<VaultDocumentResponse[]>([]);
  /** True until the player's first list arrives, so the count is never read from an empty list. */
  protected readonly loading = signal(true);
  protected readonly error = signal<string | null>(null);

  protected readonly form = this.fb.nonNullable.group({
    type: ['' as VaultDocumentType | '', Validators.required],
    title: ['', Validators.maxLength(120)],
    expiresOn: [''],
    holderLabel: ['', Validators.maxLength(MAX_HOLDER)],
  });
  /** ID documents (#30): whether the type picked is one, for the note and the holder field. */
  private readonly pickedType = toSignal(this.form.controls.type.valueChanges, { initialValue: this.form.controls.type.value });
  protected readonly pickingId = computed(() => isIdType(this.pickedType()));
  protected readonly maxHolder = MAX_HOLDER;
  protected readonly idLinkHours = ID_LINK_HOURS;
  /** The explicit "yes, share this ID" a link to an ID document needs. */
  protected readonly shareIdConfirmed = signal(false);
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
  /** Expiring items (#29): the document whose expiry date is being changed, and the new date ('' = no expiry). */
  protected readonly expiryFor = signal<string | null>(null);
  protected readonly expiryValue = signal('');
  protected readonly expiryError = signal<string | null>(null);
  /** How many of the player's documents are expiring or expired. */
  protected readonly expiryTally = computed(() => expiryCounts(this.documents()));
  /** The document whose older versions are shown. */
  protected readonly showingVersions = signal<string | null>(null);
  /** The document whose read fields and suggested deadlines are shown (#48). */
  protected readonly showingReading = signal<string | null>(null);
  /** The document waiting for "Yes, delete". */
  protected readonly confirmingDelete = signal<string | null>(null);
  protected readonly rowError = signal<string | null>(null);
  protected readonly busy = signal(false);

  /** The document whose detail panel (share links and activity) is open. */
  protected readonly detailsFor = signal<string | null>(null);
  protected readonly links = signal<VaultShareLinkResponse[]>([]);
  protected readonly audit = signal<VaultAuditEntryResponse[]>([]);
  protected readonly detailsLoading = signal(false);
  protected readonly detailsError = signal<string | null>(null);
  /** The new link's version ('' = current) and lifetime in days. */
  protected readonly linkVersion = signal('');
  protected readonly linkDays = signal<number | null>(DEFAULT_LINK_DAYS);
  /** The link just made: its full address is shown this once, as the API keeps only the token's hash. */
  protected readonly newLinkUrl = signal<string | null>(null);
  protected readonly copied = signal(false);
  protected readonly linkError = signal<string | null>(null);
  protected readonly confirmingRevoke = signal<string | null>(null);
  /** Drops links and activity of a document whose panel is no longer open, or an older reload. */
  private readonly detailsLoad = new LatestRequest();

  /** Power-ups (#27): the pinned documents, in the owner's order, shown as a strip above the list. */
  protected readonly powerUps = computed(() => powerUpsOf(this.documents()));
  protected readonly maxPowerUps = MAX_POWER_UPS;
  protected readonly powerUpError = signal<string | null>(null);
  /** The share link just made from the strip: which document, its full address, and whether it reached the clipboard. */
  protected readonly powerUpLink = signal<{ id: string; title: string; url: string; copied: boolean } | null>(null);

  constructor() {
    effect(() => {
      const entity = this.session.activeEntity();
      this.uploadError.set(null);
      this.uploaded.set(null);
      this.closeRowForms();
      this.closeDetails();
      this.powerUpError.set(null);
      this.powerUpLink.set(null);
      if (entity) void this.load(entity.id, true);
    });
    inject(DestroyRef).onDestroy(() => this.stopPolling());
  }

  private poll: ReturnType<typeof setTimeout> | null = null;

  private stopPolling(): void {
    if (this.poll) clearTimeout(this.poll);
    this.poll = null;
  }

  /** Documents waiting for the intake worker (#47) change on their own: look again shortly. */
  private pollIfWaiting(entityId: string): void {
    this.stopPolling();
    if (anyWaiting(this.documents())) this.poll = setTimeout(() => void this.load(entityId, false, true), READING_POLL_MS);
  }

  /** Drops documents for a player that is no longer selected, or an older reload. */
  private readonly documentsLoad = new LatestRequest();

  /** fresh: another player's list is on screen, so clear it while this one loads. quiet: a look again while reading, not shown as loading. */
  private async load(entityId: string, fresh = false, quiet = false): Promise<void> {
    const isCurrent = this.documentsLoad.start();
    this.stopPolling();
    if (fresh) this.documents.set([]);
    if (!quiet) this.loading.set(true);
    this.error.set(null);
    try {
      const list = await this.api.invoke(listVaultDocuments, { entityId });
      if (!isCurrent() || this.session.activeEntity()?.id !== entityId) return;
      this.documents.set(list);
      this.pollIfWaiting(entityId);
    } catch {
      if (isCurrent()) this.error.set('Could not load documents.');
    } finally {
      if (isCurrent()) this.loading.set(false);
    }
  }

  /**
   * A change made here (a pin, a new version, a date, a delete, Read again), applied to the list on screen. A look again that
   * was already on its way (#47) would put back the list from before the change, so it is dropped, and the next one is
   * started from here. A change for a player that is no longer selected does nothing: that player's list is not on screen,
   * and the load for the one that is must still land.
   */
  private changeList(entityId: string, change: (list: VaultDocumentResponse[]) => VaultDocumentResponse[]): void {
    if (this.session.activeEntity()?.id !== entityId) return;
    this.documentsLoad.start();
    this.loading.set(false);
    this.documents.update(change);
    this.pollIfWaiting(entityId);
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
    const { type, title, expiresOn, holderLabel } = this.form.getRawValue();
    const isId = isIdType(type);
    const problem = !type
      ? 'Choose a document type.'
      : this.form.controls.title.invalid
        ? 'Keep the title to 120 characters.'
        : isId && looksLikeIdNumber(title)
          ? ID_NUMBER_IN_TITLE
          : isId && holderLabel.trim().length > MAX_HOLDER
            ? `Keep the holder to ${MAX_HOLDER} characters.`
            : isId && looksLikeIdNumber(holderLabel)
              ? ID_NUMBER_IN_HOLDER
              : precheckDocument(this.file());
    if (problem) {
      this.uploadError.set(problem);
      return;
    }

    this.uploading.set(true);
    this.uploadError.set(null);
    try {
      const saved = await this.api.invoke(uploadVaultDocument, {
        entityId: entity.id,
        body: {
          file: this.file()!,
          type: type as VaultDocumentType,
          title: title.trim() || undefined,
          expiresOn: expiresOn || undefined,
          holderLabel: (isId && holderLabel.trim()) || undefined,
        },
      });
      this.uploaded.set(saved.title);
      this.form.reset({ type: '', title: '', expiresOn: '', holderLabel: '' });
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

  protected toggleReading(d: VaultDocumentResponse): void {
    this.showingReading.update((id) => (id === d.id ? null : d.id));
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
      if (this.session.activeEntity()?.id !== d.entityId) return;
      this.changeList(d.entityId, (list) => list.map((x) => (x.id === saved.id ? saved : x)));
      this.closeRowForms();
    } catch (e) {
      this.versionError.set(problemText(e, 'The upload failed. Try again.'));
    } finally {
      this.busy.set(false);
    }
  }

  /** Sends the document to the intake worker again (#47), with a fresh read link. */
  protected async readAgain(d: VaultDocumentResponse): Promise<void> {
    if (this.busy()) return;
    this.busy.set(true);
    this.rowError.set(null);
    try {
      const sent = await this.api.invoke(readVaultDocumentAgain, { id: d.id, entityId: d.entityId });
      if (this.session.activeEntity()?.id !== d.entityId) return;
      this.changeList(d.entityId, (list) => list.map((x) => (x.id === sent.id ? sent : x)));
    } catch (e) {
      if (this.session.activeEntity()?.id === d.entityId) this.rowError.set(problemText(e, 'Could not send it to be read. Try again.'));
    } finally {
      this.busy.set(false);
    }
  }

  protected startExpiry(d: VaultDocumentResponse): void {
    this.closeRowForms();
    this.expiryFor.set(d.id);
    this.expiryValue.set(d.expiresOn ?? '');
  }

  /** Saves the new expiry date (or none): a later date refreshes an expiring or expired document. */
  protected async saveExpiry(d: VaultDocumentResponse, clear = false): Promise<void> {
    if (this.busy()) return;
    this.busy.set(true);
    this.expiryError.set(null);
    try {
      const saved = await this.api.invoke(setVaultDocumentExpiry, {
        id: d.id,
        entityId: d.entityId,
        body: { expiresOn: clear ? null : this.expiryValue() || null },
      });
      this.changeList(d.entityId, (list) => list.map((x) => (x.id === saved.id ? saved : x)));
      this.closeRowForms();
      if (this.detailsFor() === d.id) void this.loadDetails(saved);
    } catch (e) {
      this.expiryError.set(problemText(e, 'Could not change the date. Try again.'));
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
      this.changeList(d.entityId, (list) => list.filter((x) => x.id !== d.id));
      this.confirmingDelete.set(null);
      if (this.powerUpLink()?.id === d.id) this.powerUpLink.set(null);
      if (this.detailsFor() === d.id) this.closeDetails();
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
    this.expiryFor.set(null);
    this.expiryValue.set('');
    this.expiryError.set(null);
    this.confirmingDelete.set(null);
    this.rowError.set(null);
  }

  // Share links and activity (#26).

  protected toggleDetails(d: VaultDocumentResponse): void {
    if (this.detailsFor() === d.id) {
      this.closeDetails();
      return;
    }
    this.closeDetails();
    this.detailsFor.set(d.id);
    void this.loadDetails(d, true);
  }

  protected closeDetails(): void {
    this.detailsLoad.start();
    this.detailsFor.set(null);
    this.links.set([]);
    this.audit.set([]);
    this.detailsLoading.set(false);
    this.detailsError.set(null);
    this.linkVersion.set('');
    this.linkDays.set(DEFAULT_LINK_DAYS);
    this.shareIdConfirmed.set(false);
    this.newLinkUrl.set(null);
    this.copied.set(false);
    this.linkError.set(null);
    this.confirmingRevoke.set(null);
  }

  /** Loads the document's links and activity. fresh: clear what is shown while it loads. */
  protected async loadDetails(d: VaultDocumentResponse, fresh = false): Promise<void> {
    const isCurrent = this.detailsLoad.start();
    if (fresh) {
      this.links.set([]);
      this.audit.set([]);
    }
    this.detailsLoading.set(true);
    this.detailsError.set(null);
    try {
      const [links, audit] = await Promise.all([
        this.api.invoke(listVaultShareLinks, { id: d.id, entityId: d.entityId }),
        this.api.invoke(listVaultAudit, { id: d.id, entityId: d.entityId }),
      ]);
      if (isCurrent()) {
        this.links.set(links);
        this.audit.set(audit);
      }
    } catch {
      if (isCurrent()) this.detailsError.set('Could not load the links and activity.');
    } finally {
      if (isCurrent()) this.detailsLoading.set(false);
    }
  }

  protected setLinkDays(value: string): void {
    this.linkDays.set(value === '' ? null : Number(value));
  }

  /** Makes a share link and shows its address once. */
  protected async createLink(d: VaultDocumentResponse): Promise<void> {
    // An ID document (#30): only on an explicit yes, and for 24 hours (1 day).
    const problem = d.isIdDocument
      ? this.shareIdConfirmed()
        ? null
        : 'Tick "Yes, share this ID" first: it is an ID document.'
      : precheckLinkDays(this.linkDays());
    if (problem) {
      this.linkError.set(problem);
      return;
    }
    if (this.busy()) return;
    this.busy.set(true);
    this.linkError.set(null);
    this.newLinkUrl.set(null);
    this.copied.set(false);
    try {
      const version = this.linkVersion() ? Number(this.linkVersion()) : null;
      const created = await this.api.invoke(createVaultShareLink, {
        id: d.id,
        entityId: d.entityId,
        body: d.isIdDocument ? { version, days: 1, shareIdDocument: true } : { version, days: this.linkDays() },
      });
      if (this.detailsFor() !== d.id) return;
      this.shareIdConfirmed.set(false);
      this.newLinkUrl.set(shareUrl(window.location.origin, created.url));
      void this.loadDetails(d);
    } catch (e) {
      if (this.detailsFor() === d.id) this.linkError.set(problemText(e, 'Could not make the link. Try again.'));
    } finally {
      this.busy.set(false);
    }
  }

  protected async copyLink(): Promise<void> {
    const url = this.newLinkUrl();
    if (!url) return;
    try {
      await navigator.clipboard.writeText(url);
      this.copied.set(true);
    } catch {
      this.linkError.set('Could not copy it: select the link and copy it yourself.');
    }
  }

  protected async revoke(d: VaultDocumentResponse, link: VaultShareLinkResponse): Promise<void> {
    if (this.busy()) return;
    this.busy.set(true);
    this.linkError.set(null);
    try {
      await this.api.invoke(revokeVaultShareLink, { id: d.id, linkId: link.id, entityId: d.entityId });
      this.confirmingRevoke.set(null);
      if (this.detailsFor() === d.id) void this.loadDetails(d);
    } catch (e) {
      if (this.detailsFor() === d.id) this.linkError.set(problemText(e, 'Could not revoke it. Try again.'));
    } finally {
      this.busy.set(false);
    }
  }
  // Power-ups (#27).

  /** Pins the document last, or unpins it. */
  protected togglePowerUp(d: VaultDocumentResponse): Promise<void> {
    return this.changePowerUps(d, d.powerUpPosition == null ? 'pin' : 'unpin');
  }

  /** Moves the power-up at <index> in the strip one place earlier (-1) or later (+1). */
  protected movePowerUp(d: VaultDocumentResponse, index: number, by: -1 | 1): Promise<void> {
    return this.changePowerUps(d, 'pin', index + by);
  }

  private async changePowerUps(d: VaultDocumentResponse, change: 'pin' | 'unpin', position: number | null = null): Promise<void> {
    if (this.busy()) return;
    this.busy.set(true);
    this.powerUpError.set(null);
    try {
      const powerUps =
        change === 'pin'
          ? await this.api.invoke(pinVaultPowerUp, { id: d.id, entityId: d.entityId, body: { position } })
          : await this.api.invoke(unpinVaultPowerUp, { id: d.id, entityId: d.entityId });
      if (this.session.activeEntity()?.id !== d.entityId) return;
      this.changeList(d.entityId, (list) => applyPowerUps(list, powerUps));
      if (change === 'unpin' && this.powerUpLink()?.id === d.id) this.powerUpLink.set(null);
    } catch (e) {
      if (this.session.activeEntity()?.id === d.entityId) {
        this.powerUpError.set(problemText(e, change === 'pin' ? 'Could not pin it. Try again.' : 'Could not unpin it. Try again.'));
      }
    } finally {
      this.busy.set(false);
    }
  }

  /** One click: a share link for the current version, lasting the default 7 days, copied to the clipboard. It is in the audit log. */
  protected async copyPowerUpLink(d: VaultDocumentResponse): Promise<void> {
    if (this.busy()) return;
    this.busy.set(true);
    this.powerUpError.set(null);
    this.powerUpLink.set(null);
    let url: string;
    try {
      const created = await this.api.invoke(createVaultShareLink, {
        id: d.id,
        entityId: d.entityId,
        body: { version: null, days: DEFAULT_LINK_DAYS },
      });
      if (this.session.activeEntity()?.id !== d.entityId) return;
      url = shareUrl(window.location.origin, created.url);
    } catch (e) {
      if (this.session.activeEntity()?.id === d.entityId) this.powerUpError.set(problemText(e, 'Could not make the link. Try again.'));
      return;
    } finally {
      this.busy.set(false);
    }
    let copied = true;
    try {
      await navigator.clipboard.writeText(url);
    } catch {
      copied = false;
    }
    if (this.session.activeEntity()?.id !== d.entityId) return;
    this.powerUpLink.set({ id: d.id, title: d.title, url, copied });
    // An open panel for this document shows the new link and its log entry.
    if (this.detailsFor() === d.id) void this.loadDetails(d);
  }
}

function problemText(e: unknown, fallback: string): string {
  const err = (e as { error?: { title?: string; errors?: Record<string, string[]> } }).error;
  const first = err?.errors ? Object.values(err.errors)[0]?.[0] : undefined;
  return first ?? err?.title ?? fallback;
}
