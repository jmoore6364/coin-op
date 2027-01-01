import { Component, computed, effect, inject, input, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { Api } from '../../api/api';
import { listVaultDocuments } from '../../api/fn/documents/list-vault-documents';
import { addClientRequirement } from '../../api/fn/clients/add-client-requirement';
import { deleteClientRequirement } from '../../api/fn/clients/delete-client-requirement';
import { listClientRequirements } from '../../api/fn/clients/list-client-requirements';
import { renewClientRequirement } from '../../api/fn/clients/renew-client-requirement';
import { updateClientRequirement } from '../../api/fn/clients/update-client-requirement';
import { ClientRequirementResponse } from '../../api/models/client-requirement-response';
import { RequirementDetails } from '../../api/models/requirement-details';
import { RequirementRecurrence } from '../../api/models/requirement-recurrence';
import { RequirementType } from '../../api/models/requirement-type';
import { LatestRequest } from '../../core/latest';
import { SessionStore } from '../../core/session.store';
import { formatDay, today } from '../lives/money';
import {
  documentLabel,
  nextRenewBy,
  onLevelsLabel,
  renewByLabel,
  REQUIREMENT_RECURRENCE_LABEL,
  REQUIREMENT_RECURRENCES,
  REQUIREMENT_STATUS_LABEL,
  REQUIREMENT_STATUS_PILL,
  REQUIREMENT_TYPE_LABEL,
  REQUIREMENT_TYPES,
} from './requirements';
import { problemText } from './worlds';

/** What is being asked about one requirement. */
export type RequirementAction = { requirement: ClientRequirementResponse; kind: 'renew' | 'delete' };

/**
 * Worlds (#42): the documents a client asks for (a certificate of insurance, bank proof, a workers' comp form, a W-9) and
 * when each must be renewed by. Each date becomes a Levels deadline about 30 days ahead. A requirement can name the Inventory
 * document that answers it; renewing moves a recurring one on a period, or to the date given.
 */
@Component({
  selector: 'co-client-requirements',
  imports: [ReactiveFormsModule],
  templateUrl: './client-requirements.html',
})
export class ClientRequirements {
  private readonly api = inject(Api);
  private readonly fb = inject(FormBuilder);
  protected readonly session = inject(SessionStore);

  readonly entityId = input.required<string>();
  readonly clientId = input.required<string>();
  readonly clientName = input.required<string>();

  protected readonly types = REQUIREMENT_TYPES;
  protected readonly recurrences = REQUIREMENT_RECURRENCES;
  protected readonly typeLabel = REQUIREMENT_TYPE_LABEL;
  protected readonly recurrenceLabel = REQUIREMENT_RECURRENCE_LABEL;
  protected readonly statusLabel = REQUIREMENT_STATUS_LABEL;
  protected readonly statusPill = REQUIREMENT_STATUS_PILL;
  protected readonly renewByLabel = renewByLabel;
  protected readonly onLevelsLabel = onLevelsLabel;
  protected readonly formatDay = formatDay;

  protected readonly requirements = signal<ClientRequirementResponse[]>([]);
  protected readonly loading = signal(true);
  protected readonly error = signal<string | null>(null);
  protected readonly notice = signal<string | null>(null);
  /** The player's Inventory documents (ID documents left out), to link one. */
  protected readonly documents = signal<{ id: string; title: string }[]>([]);
  private readonly documentTitles = computed(() => new Map(this.documents().map((d) => [d.id, d.title])));

  /** 'new', the id being edited, or null. */
  protected readonly editing = signal<string | null>(null);
  protected readonly formError = signal<string | null>(null);
  protected readonly action = signal<RequirementAction | null>(null);
  protected readonly actionError = signal<string | null>(null);
  protected readonly saving = signal(false);

  protected readonly form = this.fb.nonNullable.group({
    type: this.fb.nonNullable.control<RequirementType>('CertificateOfInsurance'),
    name: [''],
    renewBy: [today(), Validators.required],
    recurrence: this.fb.nonNullable.control<RequirementRecurrence>('Yearly'),
    documentId: [''],
    notes: [''],
  });

  protected readonly renewForm = this.fb.nonNullable.group({ nextRenewBy: [''], documentId: [''] });
  /** The date the renew form started with: sent as "one period on" when left alone. */
  private renewDefault: string | null = null;

  private readonly load = new LatestRequest();
  private readonly loadDocs = new LatestRequest();
  private lastKey = '';

  constructor() {
    effect(() => {
      const entityId = this.entityId();
      const clientId = this.clientId();
      const key = `${entityId}:${clientId}`;
      // Another client's requirements never stay up while this one's load.
      if (key !== this.lastKey) {
        this.lastKey = key;
        this.requirements.set([]);
        this.editing.set(null);
        this.action.set(null);
        this.notice.set(null);
      }
      void this.reload(entityId, clientId);
      void this.reloadDocuments(entityId);
    });
  }

  protected docLabel(id: string | null | undefined): string {
    return documentLabel(id, this.documentTitles(), this.session.arcadeMode());
  }

  protected isAsking(r: ClientRequirementResponse): 'renew' | 'delete' | null {
    const a = this.action();
    return a && a.requirement.id === r.id ? a.kind : null;
  }

  protected startAdd(): void {
    this.action.set(null);
    this.form.reset({ type: 'CertificateOfInsurance', name: '', renewBy: today(), recurrence: 'Yearly', documentId: '', notes: '' });
    this.formError.set(null);
    this.editing.set('new');
  }

  protected startEdit(r: ClientRequirementResponse): void {
    this.action.set(null);
    this.form.reset({
      type: r.type,
      name: r.type === 'Other' || r.name !== REQUIREMENT_TYPE_LABEL[r.type] ? r.name : '',
      renewBy: r.renewBy,
      recurrence: r.recurrence,
      documentId: r.documentId ?? '',
      notes: r.notes ?? '',
    });
    this.formError.set(null);
    this.editing.set(r.id);
  }

  protected ask(r: ClientRequirementResponse, kind: 'renew' | 'delete'): void {
    this.editing.set(null);
    this.actionError.set(null);
    if (kind === 'renew') {
      this.renewDefault = nextRenewBy(r.renewBy, r.recurrence, r.anchorDay);
      this.renewForm.reset({ nextRenewBy: this.renewDefault ?? '', documentId: '' });
    }
    this.action.set({ requirement: r, kind });
  }

  protected async save(): Promise<void> {
    const v = this.form.getRawValue();
    if (!v.renewBy) {
      this.formError.set('Pick the renew-by date.');
      return;
    }
    if (v.type === 'Other' && !v.name.trim()) {
      this.formError.set('Name the document the client asks for.');
      return;
    }
    const body: RequirementDetails = {
      type: v.type,
      name: v.name.trim() || null,
      renewBy: v.renewBy,
      recurrence: v.recurrence,
      documentId: v.documentId || null,
      notes: v.notes.trim() || null,
    };
    const entityId = this.entityId();
    const editing = this.editing();
    this.saving.set(true);
    this.formError.set(null);
    try {
      const saved =
        editing === 'new'
          ? await this.api.invoke(addClientRequirement, { clientId: this.clientId(), entityId, body })
          : await this.api.invoke(updateClientRequirement, { id: editing!, entityId, body });
      this.editing.set(null);
      this.notice.set(`${editing === 'new' ? 'Added' : 'Saved'} ${saved.name}.`);
      await this.reload(entityId, this.clientId());
    } catch (e) {
      this.formError.set(problemText(e, 'Could not save the requirement.'));
    } finally {
      this.saving.set(false);
    }
  }

  protected async confirm(): Promise<void> {
    const a = this.action();
    if (!a) return;
    const entityId = this.entityId();
    this.saving.set(true);
    this.actionError.set(null);
    try {
      if (a.kind === 'delete') {
        await this.api.invoke(deleteClientRequirement, { id: a.requirement.id, entityId });
        this.notice.set(`Deleted ${a.requirement.name}.`);
      } else {
        const v = this.renewForm.getRawValue();
        if (!v.nextRenewBy) {
          this.actionError.set('Pick the next renew-by date.');
          return;
        }
        const renewed = await this.api.invoke(renewClientRequirement, {
          id: a.requirement.id,
          entityId,
          body: { nextRenewBy: v.nextRenewBy === this.renewDefault ? null : v.nextRenewBy, documentId: v.documentId || null },
        });
        this.notice.set(`${renewed.name} renewed: next due ${formatDay(renewed.renewBy)}.`);
      }
      this.action.set(null);
      await this.reload(entityId, this.clientId());
    } catch (e) {
      this.actionError.set(problemText(e, a.kind === 'delete' ? 'Could not delete the requirement.' : 'Could not renew the requirement.'));
    } finally {
      this.saving.set(false);
    }
  }

  private async reload(entityId: string, clientId: string): Promise<void> {
    const isCurrent = this.load.start();
    this.loading.set(true);
    this.error.set(null);
    try {
      const list = await this.api.invoke(listClientRequirements, { entityId, clientId });
      if (isCurrent()) this.requirements.set(list);
    } catch {
      if (isCurrent()) this.error.set('Could not load the requirements.');
    } finally {
      if (isCurrent()) this.loading.set(false);
    }
  }

  /** The documents to link. Without them the requirements still show; a linked one shows as not found. */
  private async reloadDocuments(entityId: string): Promise<void> {
    const isCurrent = this.loadDocs.start();
    this.documents.set([]);
    try {
      const docs = await this.api.invoke(listVaultDocuments, { entityId });
      if (isCurrent()) {
        this.documents.set(
          docs
            .filter((d) => !d.isIdDocument)
            .map((d) => ({ id: d.id, title: d.title }))
            .sort((a, b) => a.title.localeCompare(b.title)),
        );
      }
    } catch {
      // Linking is optional: the list stays empty.
    }
  }
}
