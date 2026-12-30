import { Component, computed, effect, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { Api } from '../../api/api';
import { completeDeadline } from '../../api/fn/deadlines/complete-deadline';
import { createDeadline } from '../../api/fn/deadlines/create-deadline';
import { deleteDeadline } from '../../api/fn/deadlines/delete-deadline';
import { listDeadlines } from '../../api/fn/deadlines/list-deadlines';
import { skipDeadline } from '../../api/fn/deadlines/skip-deadline';
import { updateDeadline } from '../../api/fn/deadlines/update-deadline';
import { DeadlineDetails } from '../../api/models/deadline-details';
import { DeadlineKind } from '../../api/models/deadline-kind';
import { DeadlineRecurrence } from '../../api/models/deadline-recurrence';
import { DeadlineResponse } from '../../api/models/deadline-response';
import { DeadlineStatus } from '../../api/models/deadline-status';
import { LatestRequest } from '../../core/latest';
import { NAV } from '../../core/nav';
import { SessionStore } from '../../core/session.store';
import { formatDay, today } from '../lives/money';
import { daysLeftLabel, daysLeftPill, KIND_LABEL, KINDS, overdueCount, RECURRENCE_LABEL, RECURRENCES, STATUSES } from './levels';

type Action = 'complete' | 'skip' | 'delete';

const ACTION_QUESTION: Record<Action, string> = { complete: 'Mark it done?', skip: 'Skip this one?', delete: 'Delete it?' };
const ACTION_YES: Record<Action, string> = { complete: 'Yes, done', skip: 'Yes, skip', delete: 'Yes, delete' };

/**
 * Levels (Deadlines, #31): the selected player's filings, renewals, client requirements and tasks, soonest first.
 * Closing a repeating one (done or skipped) brings up the next occurrence.
 */
@Component({
  selector: 'co-levels-page',
  imports: [ReactiveFormsModule],
  templateUrl: './levels.page.html',
})
export class LevelsPage {
  private readonly api = inject(Api);
  private readonly fb = inject(FormBuilder);
  protected readonly session = inject(SessionStore);

  protected readonly item = NAV.find((n) => n.path === 'levels')!;
  protected readonly kinds = KINDS;
  protected readonly recurrences = RECURRENCES;
  protected readonly statuses = STATUSES;
  protected readonly kindLabel = KIND_LABEL;
  protected readonly recurrenceLabel = RECURRENCE_LABEL;
  protected readonly formatDay = formatDay;
  protected readonly daysLeftLabel = daysLeftLabel;
  protected readonly daysLeftPill = daysLeftPill;
  protected readonly actionQuestion = ACTION_QUESTION;
  protected readonly actionYes = ACTION_YES;

  protected readonly deadlines = signal<DeadlineResponse[]>([]);
  /** Which list: open (the default), done or skipped. */
  protected readonly view = signal<DeadlineStatus>('Open');
  protected readonly loading = signal(true);
  protected readonly error = signal<string | null>(null);
  /** Says what happened after a deadline is closed, e.g. the next occurrence's due date. */
  protected readonly notice = signal<string | null>(null);

  /** null = form closed, 'new' = adding, otherwise the id being edited. */
  protected readonly editing = signal<string | 'new' | null>(null);
  protected readonly confirming = signal<{ id: string; action: Action } | null>(null);
  protected readonly busy = signal<string | null>(null);
  protected readonly saving = signal(false);
  protected readonly formError = signal<string | null>(null);

  protected readonly overdue = computed(() => (this.view() === 'Open' ? overdueCount(this.deadlines()) : 0));

  protected readonly form = this.fb.nonNullable.group({
    title: ['', [Validators.required, Validators.maxLength(120)]],
    kind: ['Filing' as DeadlineKind, Validators.required],
    dueDate: [today(), Validators.required],
    recurrence: ['None' as DeadlineRecurrence, Validators.required],
    notes: ['', Validators.maxLength(2000)],
  });

  /** Drops a list for a player or view that is no longer selected. */
  private readonly deadlinesLoad = new LatestRequest();
  private lastKey = '';

  constructor() {
    effect(() => {
      const entity = this.session.activeEntity();
      const view = this.view();
      if (entity) void this.load(entity.id, view);
    });
  }

  private async load(entityId: string, status: DeadlineStatus): Promise<void> {
    const isCurrent = this.deadlinesLoad.start();
    const key = `${entityId}|${status}`;
    // Another player's or view's rows never stay up while the new ones load.
    if (key !== this.lastKey) {
      // An add or edit form belongs to the player it was opened for: close it when the player changes.
      if (entityId !== this.lastKey.split('|')[0]) this.editing.set(null);
      this.deadlines.set([]);
      this.confirming.set(null);
      this.lastKey = key;
    }
    this.loading.set(true);
    this.error.set(null);
    try {
      const list = await this.api.invoke(listDeadlines, { entityId, status });
      if (isCurrent()) this.deadlines.set(list);
    } catch {
      if (isCurrent()) this.error.set('Could not load deadlines.');
    } finally {
      if (isCurrent()) this.loading.set(false);
    }
  }

  private reload(): Promise<void> {
    const entity = this.session.activeEntity();
    return entity ? this.load(entity.id, this.view()) : Promise.resolve();
  }

  protected showView(status: DeadlineStatus): void {
    this.notice.set(null);
    this.view.set(status);
  }

  protected startAdd(): void {
    this.form.reset({ title: '', kind: 'Filing', dueDate: today(), recurrence: 'None', notes: '' });
    this.formError.set(null);
    this.editing.set('new');
  }

  protected startEdit(d: DeadlineResponse): void {
    this.form.reset({ title: d.title, kind: d.kind, dueDate: d.dueDate, recurrence: d.recurrence, notes: d.notes ?? '' });
    this.formError.set(null);
    this.editing.set(d.id);
  }

  protected closeForm(): void {
    this.editing.set(null);
  }

  protected async save(): Promise<void> {
    const editing = this.editing();
    const entityId = this.session.activeEntity()?.id;
    if (!editing || !entityId) return;

    const v = this.form.getRawValue();
    if (this.form.invalid || !v.title.trim()) {
      this.form.markAllAsTouched();
      this.formError.set('Fill in the title and the due date.');
      return;
    }
    const body: DeadlineDetails = {
      title: v.title.trim(),
      kind: v.kind,
      dueDate: v.dueDate,
      recurrence: v.recurrence,
      notes: v.notes.trim() || null,
    };

    this.saving.set(true);
    this.formError.set(null);
    try {
      if (editing === 'new') await this.api.invoke(createDeadline, { entityId, body });
      else await this.api.invoke(updateDeadline, { id: editing, entityId, body });
      this.editing.set(null);
      this.notice.set(null);
      await this.reload();
    } catch {
      this.formError.set('The API rejected the deadline. Check the fields and try again.');
    } finally {
      this.saving.set(false);
    }
  }

  protected ask(d: DeadlineResponse, action: Action): void {
    this.confirming.set({ id: d.id, action });
  }

  protected isConfirming(d: DeadlineResponse): Action | null {
    const c = this.confirming();
    return c && c.id === d.id ? c.action : null;
  }

  protected async confirm(d: DeadlineResponse, action: Action): Promise<void> {
    this.confirming.set(null);
    this.busy.set(d.id);
    this.error.set(null);
    try {
      if (action === 'delete') {
        await this.api.invoke(deleteDeadline, { id: d.id, entityId: d.entityId });
        this.notice.set(`Deleted ${d.title}.`);
      } else {
        const params = { id: d.id, entityId: d.entityId };
        const closed =
          action === 'complete' ? await this.api.invoke(completeDeadline, params) : await this.api.invoke(skipDeadline, params);
        const verb = action === 'complete' ? 'Done' : 'Skipped';
        this.notice.set(closed.next ? `${verb}: ${d.title}. Next one due ${formatDay(closed.next.dueDate)}.` : `${verb}: ${d.title}.`);
      }
      if (this.editing() === d.id) this.editing.set(null);
      await this.reload();
    } catch {
      this.error.set(`Could not update ${d.title}.`);
    } finally {
      this.busy.set(null);
    }
  }

  protected invalid(name: keyof typeof this.form.controls): boolean {
    const control = this.form.controls[name];
    return control.invalid && control.touched;
  }
}
