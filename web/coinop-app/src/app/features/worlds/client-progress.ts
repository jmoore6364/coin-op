import { Component, computed, effect, inject, input, signal } from '@angular/core';
import { Api } from '../../api/api';
import { listClientProgress } from '../../api/fn/clients/list-client-progress';
import { ClientProgressResponse } from '../../api/models/client-progress-response';
import { LatestRequest } from '../../core/latest';
import { formatCents, formatDay } from '../lives/money';
import { daysOverdueLabel, overdueLabel, percent, receivedOfLabel } from './progress';
import { STATUS_PILL } from './worlds';

/** One bar: received out of expected, with its figures in words for a screen reader too. */
@Component({
  selector: 'co-progress-bar',
  template: `
    <div class="flex flex-wrap items-baseline gap-x-3 text-xs mb-1">
      <span class="font-semibold text-ink2">{{ name() }}</span>
      <span class="text-ink tabular-nums" data-testid="progress-figures">{{ words() }}</span>
      <span class="text-ink3 tabular-nums" data-testid="progress-percent">{{ pct() }}%</span>
    </div>
    <div
      class="h-3 bg-surface2 border border-line"
      role="progressbar"
      aria-valuemin="0"
      aria-valuemax="100"
      [attr.aria-valuenow]="pct()"
      [attr.aria-valuetext]="words()"
      [attr.aria-label]="name()"
    >
      <div class="h-full bg-cyan" [style.width.%]="pct()"></div>
    </div>
  `,
})
export class ProgressBar {
  readonly name = input.required<string>();
  readonly received = input.required<number>();
  readonly expected = input.required<number>();
  readonly estimate = input(false);

  protected readonly pct = computed(() => percent(this.received(), this.expected()));
  protected readonly words = computed(() => receivedOfLabel(this.received(), this.expected(), this.estimate()));
}

/**
 * Worlds (#41): a client's income received against expected, across its signed contracts (all one player's) and for each:
 * to date, and over the contract's term when that is known. Overdue payments are listed and highlighted.
 */
@Component({
  selector: 'co-client-progress',
  imports: [ProgressBar],
  templateUrl: './client-progress.html',
})
export class ClientProgress {
  private readonly api = inject(Api);

  readonly entityId = input.required<string>();
  readonly clientId = input.required<string>();
  readonly clientName = input.required<string>();
  /** Bumped by the page after a change that moves the figures (a match, a waive, new terms). */
  readonly version = input(0);

  protected readonly formatCents = formatCents;
  protected readonly formatDay = formatDay;
  protected readonly overdueLabel = overdueLabel;
  protected readonly daysOverdueLabel = daysOverdueLabel;
  protected readonly statusPill = STATUS_PILL;

  protected readonly progress = signal<ClientProgressResponse | null>(null);
  protected readonly loading = signal(true);
  protected readonly error = signal<string | null>(null);

  private readonly load = new LatestRequest();
  private lastKey = '';

  constructor() {
    effect(() => {
      const entityId = this.entityId();
      const clientId = this.clientId();
      this.version();
      const key = `${entityId}:${clientId}`;
      // Another client's figures never stay up while this one's load.
      if (key !== this.lastKey) {
        this.lastKey = key;
        this.progress.set(null);
      }
      void this.reload(entityId, clientId);
    });
  }

  private async reload(entityId: string, clientId: string): Promise<void> {
    const isCurrent = this.load.start();
    this.loading.set(true);
    this.error.set(null);
    try {
      const list = await this.api.invoke(listClientProgress, { entityId, clientId });
      if (isCurrent()) this.progress.set(list[0] ?? null);
    } catch {
      if (isCurrent()) this.error.set('Could not load the income figures.');
    } finally {
      if (isCurrent()) this.loading.set(false);
    }
  }
}
