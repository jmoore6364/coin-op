import { Component, computed, effect, inject, input, signal, untracked } from '@angular/core';
import { FormBuilder, ReactiveFormsModule } from '@angular/forms';
import { Api } from '../../api/api';
import { checkVaultPacket } from '../../api/fn/documents/check-vault-packet';
import { createVaultPacket } from '../../api/fn/documents/create-vault-packet';
import { createVaultPacketLink } from '../../api/fn/documents/create-vault-packet-link';
import { deleteVaultPacket } from '../../api/fn/documents/delete-vault-packet';
import { downloadVaultPacket } from '../../api/fn/documents/download-vault-packet';
import { listVaultPacketLinks } from '../../api/fn/documents/list-vault-packet-links';
import { listVaultPackets } from '../../api/fn/documents/list-vault-packets';
import { revokeVaultPacketLink } from '../../api/fn/documents/revoke-vault-packet-link';
import { updateVaultPacket } from '../../api/fn/documents/update-vault-packet';
import { VaultDocumentResponse } from '../../api/models/vault-document-response';
import { VaultPacketLinkResponse } from '../../api/models/vault-packet-link-response';
import { VaultPacketResponse } from '../../api/models/vault-packet-response';
import { LatestRequest } from '../../core/latest';
import { SessionStore } from '../../core/session.store';
import { fileNameFrom } from '../coins/ledger-export';
import { formatUploaded } from '../receipts/receipts';
import { DEFAULT_LINK_DAYS, LINK_STATE_LABEL, linkStatePill, shareUrl, TYPE_LABEL } from './inventory';
import { listedTitle, MAX_PACKET_DOCUMENTS, MAX_PACKET_NAME, MAX_PACKET_RECIPIENT, moveItem, precheckPacket, saveFile } from './packets';

type PacketAction = 'download' | 'link';

/**
 * Vendor packets (#28) on the Inventory page: saved templates of the selected player's documents, in order. "Get packet" gives
 * one ZIP of each document's current version (fetched with a POST, since getting it records the send, then saved); "Share
 * link" gives the whole packet as a 7-day link. When a listed document was deleted or has expired, the warnings show first
 * and the owner confirms inline. Nothing is emailed.
 */
@Component({
  selector: 'co-packets-panel',
  imports: [ReactiveFormsModule],
  templateUrl: './packets.panel.html',
})
export class PacketsPanel {
  private readonly api = inject(Api);
  private readonly fb = inject(FormBuilder);
  protected readonly session = inject(SessionStore);

  /** The selected player's id, and its live documents (from the page). */
  readonly entityId = input<string | null>(null);
  readonly documents = input<readonly VaultDocumentResponse[]>([]);

  protected readonly typeLabel = TYPE_LABEL;
  protected readonly maxName = MAX_PACKET_NAME;
  protected readonly maxRecipient = MAX_PACKET_RECIPIENT;
  protected readonly maxDocuments = MAX_PACKET_DOCUMENTS;
  protected readonly linkStateLabel = LINK_STATE_LABEL;
  protected readonly linkStatePill = linkStatePill;
  protected readonly formatUploaded = formatUploaded;

  protected readonly packets = signal<VaultPacketResponse[]>([]);
  protected readonly loading = signal(true);
  protected readonly error = signal<string | null>(null);
  protected readonly busy = signal(false);
  private readonly packetsLoad = new LatestRequest();

  /** The template being edited ('new' for a new one), its fields and its documents in order. */
  protected readonly editing = signal<string | null>(null);
  protected readonly form = this.fb.nonNullable.group({ name: [''], recipientLabel: [''] });
  protected readonly chosen = signal<string[]>([]);
  protected readonly formError = signal<string | null>(null);

  protected readonly confirmingDelete = signal<string | null>(null);
  protected readonly rowError = signal<{ id: string; text: string } | null>(null);

  /** A send waiting for "Yes, continue" because of warnings. */
  protected readonly pending = signal<{ id: string; action: PacketAction; warnings: string[] } | null>(null);
  /** The last send: a ZIP saved, or a link to copy (shown once). */
  protected readonly done = signal<{ id: string; text: string; url?: string; copied?: boolean } | null>(null);

  /** The packet whose share links are shown, and those links. */
  protected readonly linksFor = signal<string | null>(null);
  protected readonly links = signal<VaultPacketLinkResponse[]>([]);
  protected readonly linksLoading = signal(false);
  protected readonly confirmingRevoke = signal<string | null>(null);
  private readonly linksLoad = new LatestRequest();

  /** Saves the fetched ZIP; tests put a fake here. */
  saveZip: (file: Blob, name: string) => void = saveFile;

  protected readonly titles = computed(() => new Map(this.documents().map((d) => [d.id, d.title])));
  /** Documents not yet in the template being edited, for the "Add" picker. ID documents (#30) never go in a packet. */
  protected readonly addable = computed(() => {
    const chosen = new Set(this.chosen());
    return this.documents().filter((d) => !chosen.has(d.id) && !d.isIdDocument);
  });
  /** Whether the player has ID documents, which the picker leaves out. */
  protected readonly hasIdDocuments = computed(() => this.documents().some((d) => d.isIdDocument));

  constructor() {
    effect(() => {
      const entity = this.entityId();
      untracked(() => {
        this.closeEditor();
        this.confirmingDelete.set(null);
        this.rowError.set(null);
        this.pending.set(null);
        this.done.set(null);
        this.closeLinks();
        if (entity) void this.load(entity);
        else {
          this.packetsLoad.start();
          this.packets.set([]);
        }
      });
    });
  }

  private async load(entityId: string): Promise<void> {
    const isCurrent = this.packetsLoad.start();
    this.packets.set([]);
    this.loading.set(true);
    this.error.set(null);
    try {
      const list = await this.api.invoke(listVaultPackets, { entityId });
      if (isCurrent()) this.packets.set(list);
    } catch {
      if (isCurrent()) this.error.set('Could not load the packets.');
    } finally {
      if (isCurrent()) this.loading.set(false);
    }
  }

  protected title(id: string): string {
    return listedTitle(id, this.titles());
  }

  protected isListed(id: string): boolean {
    return this.titles().has(id);
  }

  // Templates.

  protected startNew(): void {
    this.closeEditor();
    this.editing.set('new');
  }

  protected startEdit(p: VaultPacketResponse): void {
    this.closeEditor();
    this.editing.set(p.id);
    this.form.setValue({ name: p.name, recipientLabel: p.recipientLabel ?? '' });
    this.chosen.set([...p.documentIds]);
  }

  protected closeEditor(): void {
    this.editing.set(null);
    this.form.reset({ name: '', recipientLabel: '' });
    this.chosen.set([]);
    this.formError.set(null);
  }

  protected add(id: string, select: HTMLSelectElement): void {
    if (id && !this.chosen().includes(id)) this.chosen.update((list) => [...list, id]);
    select.value = '';
  }

  protected move(index: number, by: -1 | 1): void {
    this.chosen.update((list) => moveItem(list, index, by));
  }

  protected drop(id: string): void {
    this.chosen.update((list) => list.filter((x) => x !== id));
  }

  protected async save(): Promise<void> {
    const entityId = this.entityId();
    const editing = this.editing();
    if (!entityId || !editing || this.busy()) return;
    const { name, recipientLabel } = this.form.getRawValue();
    const problem = precheckPacket(name, recipientLabel, this.chosen());
    if (problem) {
      this.formError.set(problem);
      return;
    }
    this.busy.set(true);
    this.formError.set(null);
    const body = { name: name.trim(), recipientLabel: recipientLabel.trim() || null, documentIds: this.chosen() };
    try {
      const saved =
        editing === 'new'
          ? await this.api.invoke(createVaultPacket, { entityId, body })
          : await this.api.invoke(updateVaultPacket, { id: editing, entityId, body });
      if (this.entityId() !== entityId) return;
      this.packets.update((list) =>
        [...list.filter((p) => p.id !== saved.id), saved].sort((a, b) => a.name.localeCompare(b.name, undefined, { sensitivity: 'base' })),
      );
      this.closeEditor();
    } catch (e) {
      if (this.entityId() === entityId) this.formError.set(problemText(e, 'Could not save the packet. Try again.'));
    } finally {
      this.busy.set(false);
    }
  }

  protected async remove(p: VaultPacketResponse): Promise<void> {
    if (this.busy()) return;
    this.busy.set(true);
    this.rowError.set(null);
    try {
      await this.api.invoke(deleteVaultPacket, { id: p.id, entityId: p.entityId });
      this.packets.update((list) => list.filter((x) => x.id !== p.id));
      this.confirmingDelete.set(null);
      if (this.editing() === p.id) this.closeEditor();
      if (this.pending()?.id === p.id) this.pending.set(null);
      if (this.done()?.id === p.id) this.done.set(null);
      if (this.linksFor() === p.id) this.closeLinks();
    } catch (e) {
      this.rowError.set({ id: p.id, text: problemText(e, 'Could not delete it. Try again.') });
    } finally {
      this.busy.set(false);
    }
  }

  // Sending: check first, warn when something is left out or expired, then download or make the link.

  protected async start(p: VaultPacketResponse, action: PacketAction): Promise<void> {
    if (this.busy()) return;
    this.busy.set(true);
    this.rowError.set(null);
    this.pending.set(null);
    this.done.set(null);
    try {
      const check = await this.api.invoke(checkVaultPacket, { id: p.id, entityId: p.entityId });
      if (this.entityId() !== p.entityId) return;
      if (check.included === 0) {
        this.rowError.set({ id: p.id, text: 'None of its documents can go out: they were all deleted. Edit the packet first.' });
        return;
      }
      if (check.warnings.length > 0) {
        this.pending.set({ id: p.id, action, warnings: check.warnings });
        return;
      }
    } catch (e) {
      if (this.entityId() === p.entityId) this.rowError.set({ id: p.id, text: problemText(e, 'Could not check the packet. Try again.') });
      return;
    } finally {
      this.busy.set(false);
    }
    await this.send(p, action);
  }

  /** "Yes, continue" after the warnings. */
  protected async confirm(p: VaultPacketResponse): Promise<void> {
    const pending = this.pending();
    if (!pending || pending.id !== p.id) return;
    this.pending.set(null);
    await this.send(p, pending.action);
  }

  private async send(p: VaultPacketResponse, action: PacketAction): Promise<void> {
    if (this.busy()) return;
    if (action === 'download') {
      await this.downloadZip(p);
      return;
    }
    this.busy.set(true);
    let url: string;
    try {
      const created = await this.api.invoke(createVaultPacketLink, { id: p.id, entityId: p.entityId, body: { days: DEFAULT_LINK_DAYS } });
      if (this.entityId() !== p.entityId) return;
      url = shareUrl(window.location.origin, created.url);
    } catch (e) {
      if (this.entityId() === p.entityId) this.rowError.set({ id: p.id, text: problemText(e, 'Could not make the link. Try again.') });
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
    if (this.entityId() !== p.entityId) return;
    this.done.set({
      id: p.id,
      url,
      copied,
      text: copied ? 'Link copied. It lasts 7 days.' : 'Could not copy it: select the link and copy it yourself. It lasts 7 days.',
    });
    if (this.linksFor() === p.id) void this.loadLinks(p);
  }

  /** Gets the ZIP: a deliberate POST, since it records the send (Sent in each document's log), then saves it. */
  private async downloadZip(p: VaultPacketResponse): Promise<void> {
    this.busy.set(true);
    try {
      const response = await this.api.invoke$Response(downloadVaultPacket, { id: p.id, entityId: p.entityId });
      if (this.entityId() !== p.entityId) return;
      const name = fileNameFrom(response.headers.get('Content-Disposition'), `${p.name}.zip`);
      this.saveZip(response.body, name);
      this.done.set({ id: p.id, text: `Packet downloaded: ${name}.` });
    } catch (e) {
      if (this.entityId() === p.entityId) this.rowError.set({ id: p.id, text: problemText(e, 'Could not get the packet. Try again.') });
    } finally {
      this.busy.set(false);
    }
  }

  // The packet's share links, to see how often each was opened and to revoke them.

  protected toggleLinks(p: VaultPacketResponse): void {
    if (this.linksFor() === p.id) {
      this.closeLinks();
      return;
    }
    this.closeLinks();
    this.linksFor.set(p.id);
    void this.loadLinks(p);
  }

  protected closeLinks(): void {
    this.linksLoad.start();
    this.linksFor.set(null);
    this.links.set([]);
    this.linksLoading.set(false);
    this.confirmingRevoke.set(null);
  }

  private async loadLinks(p: VaultPacketResponse): Promise<void> {
    const isCurrent = this.linksLoad.start();
    this.linksLoading.set(true);
    try {
      const links = await this.api.invoke(listVaultPacketLinks, { id: p.id, entityId: p.entityId });
      if (isCurrent()) this.links.set(links);
    } catch (e) {
      if (isCurrent()) this.rowError.set({ id: p.id, text: problemText(e, 'Could not load the links.') });
    } finally {
      if (isCurrent()) this.linksLoading.set(false);
    }
  }

  protected async revoke(p: VaultPacketResponse, link: VaultPacketLinkResponse): Promise<void> {
    if (this.busy()) return;
    this.busy.set(true);
    this.rowError.set(null);
    try {
      await this.api.invoke(revokeVaultPacketLink, { id: p.id, linkId: link.id, entityId: p.entityId });
      this.confirmingRevoke.set(null);
      if (this.linksFor() === p.id) void this.loadLinks(p);
    } catch (e) {
      if (this.linksFor() === p.id) this.rowError.set({ id: p.id, text: problemText(e, 'Could not revoke it. Try again.') });
    } finally {
      this.busy.set(false);
    }
  }
}

function problemText(e: unknown, fallback: string): string {
  const err = (e as { error?: { title?: string; errors?: Record<string, string[]> } }).error;
  const first = err?.errors ? Object.values(err.errors)[0]?.[0] : undefined;
  return first ?? err?.title ?? fallback;
}
