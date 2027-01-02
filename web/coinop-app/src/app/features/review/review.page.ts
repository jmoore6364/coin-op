import { Component, effect, inject, signal } from '@angular/core';
import { FormArray, FormBuilder, FormControl, FormGroup, ReactiveFormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { Api } from '../../api/api';
import { listClients } from '../../api/fn/clients/list-clients';
import { confirmReviewItem } from '../../api/fn/documents/confirm-review-item';
import { listReviewItems } from '../../api/fn/documents/list-review-items';
import { rejectReviewItem } from '../../api/fn/documents/reject-review-item';
import { ClientResponse } from '../../api/models/client-response';
import { ReviewItemResponse } from '../../api/models/review-item-response';
import { LatestRequest } from '../../core/latest';
import { NAV } from '../../core/nav';
import { SessionStore } from '../../core/session.store';
import { confidenceLabel, formatIntakeValue, INTAKE_MASKED_NOTE, intakeFieldLabel } from '../inventory/inventory';
import { formatDay } from '../lives/money';
import { TermsEditor, termsGroup, TermsGroup } from '../worlds/terms-editor';
import { problemText } from '../worlds/worlds';
import {
  buildConfirm,
  confirmedMessage,
  kindHint,
  MAX_REVIEW_TITLE,
  NEW_CLIENT,
  prefill,
  REVIEW_KINDS,
  ReviewInput,
  reviewKindLabel,
  titleFor,
  documentDateFor,
  expiryFor,
} from './review';

type DeadlineGroup = FormGroup<{ id: FormControl<string>; keep: FormControl<boolean>; title: FormControl<string>; dueOn: FormControl<string> }>;

type ReviewForm = FormGroup<{
  kind: FormControl<string>;
  title: FormControl<string>;
  documentDate: FormControl<string>;
  expiresOn: FormControl<string>;
  deadlines: FormArray<DeadlineGroup>;
  contract: FormGroup<{
    clientId: FormControl<string>;
    clientName: FormControl<string>;
    title: FormControl<string>;
    startDate: FormControl<string>;
    endDate: FormControl<string>;
    terms: TermsGroup;
  }>;
}>;

/**
 * The review queue (To review, #50): documents of the selected player that the intake worker read, waiting for the owner.
 * Each shows what was read, how sure the reader was, and the deadlines it suggests. Confirm (with any edits) files it in
 * Inventory and adds the deadlines kept to Levels (and for a contract starts a draft in Worlds); reject files nothing. One
 * player at a time, like Inventory.
 */
@Component({
  selector: 'co-review-page',
  imports: [ReactiveFormsModule, RouterLink, TermsEditor],
  templateUrl: './review.page.html',
})
export class ReviewPage {
  private readonly api = inject(Api);
  private readonly fb = inject(FormBuilder);
  protected readonly session = inject(SessionStore);

  protected readonly item = NAV.find((n) => n.path === 'review')!;
  protected readonly kinds = REVIEW_KINDS;
  protected readonly kindLabel = reviewKindLabel;
  protected readonly kindHint = kindHint;
  protected readonly fieldLabel = intakeFieldLabel;
  protected readonly formatValue = formatIntakeValue;
  protected readonly confidenceLabel = confidenceLabel;
  protected readonly formatDay = formatDay;
  protected readonly maskedNote = INTAKE_MASKED_NOTE;
  protected readonly maxTitle = MAX_REVIEW_TITLE;
  protected readonly newClient = NEW_CLIENT;

  protected readonly items = signal<ReviewItemResponse[]>([]);
  protected readonly loading = signal(true);
  protected readonly error = signal<string | null>(null);
  /** The player's clients, for a contract's client picker (Worlds' own list). */
  protected readonly clients = signal<ClientResponse[]>([]);

  /** The item whose review form is open, and its form. */
  protected readonly openId = signal<string | null>(null);
  protected readonly form = signal<ReviewForm | null>(null);
  protected readonly formError = signal<string | null>(null);
  protected readonly confirmingReject = signal<string | null>(null);
  protected readonly busy = signal(false);
  /** What the last confirm or reject did. */
  protected readonly done = signal<string | null>(null);

  private readonly itemsLoad = new LatestRequest();
  private readonly clientsLoad = new LatestRequest();

  constructor() {
    effect(() => {
      const entity = this.session.activeEntity();
      this.close();
      this.done.set(null);
      this.items.set([]);
      this.clients.set([]);
      if (entity) void this.load(entity.id);
    });
  }

  private async load(entityId: string): Promise<void> {
    const isCurrent = this.itemsLoad.start();
    this.loading.set(true);
    this.error.set(null);
    void this.loadClients(entityId);
    try {
      const list = await this.api.invoke(listReviewItems, { entityId });
      if (!isCurrent() || this.session.activeEntity()?.id !== entityId) return;
      this.items.set(list);
    } catch {
      if (isCurrent()) this.error.set('Could not load the documents to review.');
    } finally {
      if (isCurrent()) this.loading.set(false);
    }
  }

  /** Worlds' clients of the player, for the picker. If they can't be loaded, a new client can still be named. */
  private async loadClients(entityId: string): Promise<void> {
    const isCurrent = this.clientsLoad.start();
    try {
      const list = await this.api.invoke(listClients, { entityId });
      if (isCurrent() && this.session.activeEntity()?.id === entityId) this.clients.set(list);
    } catch {
      // The picker then offers only a new client.
    }
  }

  protected open(item: ReviewItemResponse): void {
    this.confirmingReject.set(null);
    this.formError.set(null);
    this.done.set(null);
    this.openId.set(item.documentId);
    this.form.set(this.buildForm(prefill(item, this.clients())));
  }

  protected close(): void {
    this.openId.set(null);
    this.form.set(null);
    this.formError.set(null);
    this.confirmingReject.set(null);
  }

  private buildForm(v: ReviewInput): ReviewForm {
    const fb = this.fb.nonNullable;
    return fb.group({
      kind: v.kind,
      title: v.title,
      documentDate: v.documentDate,
      expiresOn: v.expiresOn,
      deadlines: fb.array(v.deadlines.map((d) => fb.group({ id: d.id, keep: d.keep, title: d.title, dueOn: d.dueOn }))),
      contract: fb.group({
        clientId: v.contract.clientId,
        clientName: v.contract.clientName,
        title: v.contract.title,
        startDate: v.contract.startDate,
        endDate: v.contract.endDate,
        terms: termsGroup(this.fb, v.contract.terms),
      }),
    });
  }

  /** Changing the kind fills in the title, date and expiry as that kind reads them. What was read stays as it was. */
  protected kindChanged(item: ReviewItemResponse): void {
    const form = this.form();
    if (!form) return;
    const kind = form.controls.kind.value;
    form.patchValue({
      title: titleFor(kind, item.fields, item.title),
      documentDate: documentDateFor(kind, item.fields),
      expiresOn: expiryFor(kind, item.fields, item.expiresOn),
    });
  }

  protected async confirm(item: ReviewItemResponse): Promise<void> {
    const form = this.form();
    const entityId = item.entityId;
    if (!form || this.busy()) return;
    const built = buildConfirm(form.getRawValue() as ReviewInput, this.clients());
    if ('error' in built) {
      this.formError.set(built.error);
      return;
    }
    this.busy.set(true);
    this.formError.set(null);
    try {
      const confirmed = await this.api.invoke(confirmReviewItem, { id: item.documentId, entityId, body: built.body });
      if (this.session.activeEntity()?.id !== entityId) return;
      this.items.update((list) => list.filter((i) => i.documentId !== item.documentId));
      this.close();
      this.done.set(confirmedMessage(confirmed.document?.title ?? built.body.title, confirmed.deadlinesSent, confirmed.contractDrafted, this.session.arcadeMode()));
      if (confirmed.contractDrafted) void this.loadClients(entityId);
    } catch (e) {
      if (this.session.activeEntity()?.id === entityId) this.formError.set(problemText(e, 'Could not file it. Try again.'));
    } finally {
      this.busy.set(false);
    }
  }

  protected async reject(item: ReviewItemResponse): Promise<void> {
    const entityId = item.entityId;
    if (this.busy()) return;
    this.busy.set(true);
    this.formError.set(null);
    try {
      await this.api.invoke(rejectReviewItem, { id: item.documentId, entityId });
      if (this.session.activeEntity()?.id !== entityId) return;
      this.items.update((list) => list.filter((i) => i.documentId !== item.documentId));
      this.close();
      this.done.set(`Rejected what was read from ${item.title}. Nothing was filed.`);
    } catch (e) {
      if (this.session.activeEntity()?.id === entityId) {
        this.confirmingReject.set(null);
        this.error.set(problemText(e, 'Could not reject it. Try again.'));
      }
    } finally {
      this.busy.set(false);
    }
  }

  protected deadlineControls(form: ReviewForm): DeadlineGroup[] {
    return form.controls.deadlines.controls;
  }

  protected suggestionOf(item: ReviewItemResponse, id: string) {
    return item.deadlines.find((d) => d.id === id);
  }
}
