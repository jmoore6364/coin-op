import { Component, computed, effect, inject, input, signal } from '@angular/core';
import { Api } from '../../api/api';
import { getRenewalCalendar } from '../../api/fn/clients/get-renewal-calendar';
import { RenewalCalendarResponse } from '../../api/models/renewal-calendar-response';
import { LatestRequest } from '../../core/latest';
import { formatCents, formatDay } from '../lives/money';
import { CALENDAR_KIND_LABEL, CALENDAR_KIND_PILL, daysLeftWords, groupByMonth } from './progress';

/**
 * Worlds (#41): the renewal calendar. The selected player's contract end dates (renew or let them end) and milestone
 * payments still to come, for the next 12 months, by month.
 */
@Component({
  selector: 'co-renewal-calendar',
  templateUrl: './renewal-calendar.html',
})
export class RenewalCalendar {
  private readonly api = inject(Api);

  readonly entityId = input.required<string>();
  /** Bumped by the page after a contract changes (renewed, ended, new terms). */
  readonly version = input(0);

  protected readonly formatCents = formatCents;
  protected readonly formatDay = formatDay;
  protected readonly kindLabel = CALENDAR_KIND_LABEL;
  protected readonly kindPill = CALENDAR_KIND_PILL;
  protected readonly daysLeftWords = daysLeftWords;

  protected readonly calendar = signal<RenewalCalendarResponse | null>(null);
  protected readonly months = computed(() => groupByMonth(this.calendar()?.entries ?? []));
  protected readonly loading = signal(true);
  protected readonly error = signal<string | null>(null);

  private readonly load = new LatestRequest();
  private lastEntity = '';

  constructor() {
    effect(() => {
      const entityId = this.entityId();
      this.version();
      // Another player's dates never stay up while this one's load.
      if (entityId !== this.lastEntity) {
        this.lastEntity = entityId;
        this.calendar.set(null);
      }
      void this.reload(entityId);
    });
  }

  private async reload(entityId: string): Promise<void> {
    const isCurrent = this.load.start();
    this.loading.set(true);
    this.error.set(null);
    try {
      const calendar = await this.api.invoke(getRenewalCalendar, { entityId });
      if (isCurrent()) this.calendar.set(calendar);
    } catch {
      if (isCurrent()) this.error.set('Could not load the renewal calendar.');
    } finally {
      if (isCurrent()) this.loading.set(false);
    }
  }
}
