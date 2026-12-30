import { Component, computed, effect, inject, input, output, signal, untracked } from '@angular/core';
import { Api } from '../../api/api';
import { createTransfer } from '../../api/fn/ledger/create-transfer';
import { getMileageRates } from '../../api/fn/ledger/get-mileage-rates';
import { listTransfers } from '../../api/fn/ledger/list-transfers';
import { markTransferPaid } from '../../api/fn/ledger/mark-transfer-paid';
import { updateMileageRates } from '../../api/fn/ledger/update-mileage-rates';
import { MileageRate } from '../../api/models/mileage-rate';
import { TransferKind } from '../../api/models/transfer-kind';
import { TransferResponse } from '../../api/models/transfer-response';
import { LatestRequest } from '../../core/latest';
import { SessionStore } from '../../core/session.store';
import { formatCents, formatDay, parseDollars, today } from '../lives/money';
import {
  mileageCents,
  otherEntityId,
  owedCents,
  parseMilesTenths,
  parseRate,
  rateOn,
  sideCents,
  TRANSFER_HINT,
  TRANSFER_KINDS,
  TRANSFER_LABEL,
} from './transfers';

interface RateDraft {
  from: string;
  cents: string;
}

/**
 * Transfers between the selected player and the other side (a business and Personal): owner contributions and
 * distributions, reimbursements and mileage. Each row shows only the selected player's own side.
 */
@Component({
  selector: 'co-transfer-list',
  templateUrl: './transfer-list.html',
})
export class TransferList {
  private readonly api = inject(Api);
  protected readonly session = inject(SessionStore);

  /** Bumped by the page when something else changed transfers (a business charge). */
  readonly refresh = input(0);
  /** A transfer was recorded or paid: the month totals change. */
  readonly changed = output<void>();

  protected readonly kinds = TRANSFER_KINDS;
  protected readonly kindLabel = TRANSFER_LABEL;
  protected readonly kindHint = TRANSFER_HINT;
  protected readonly formatCents = formatCents;
  protected readonly formatDay = formatDay;

  protected readonly transfers = signal<TransferResponse[]>([]);
  protected readonly rates = signal<MileageRate[]>([]);
  protected readonly ratesAreDefault = signal(true);
  protected readonly loading = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly busy = signal(false);
  protected readonly confirmingPaid = signal<string | null>(null);

  protected readonly adding = signal(false);
  protected readonly kind = signal<TransferKind>('OwnerContribution');
  protected readonly withId = signal('');
  protected readonly on = signal(today());
  protected readonly amount = signal('');
  protected readonly miles = signal('');
  protected readonly memo = signal('');
  protected readonly formError = signal<string | null>(null);

  protected readonly editingRates = signal(false);
  protected readonly rateDrafts = signal<RateDraft[]>([]);

  protected readonly playerKind = computed(() => this.session.activeEntity()?.kind ?? 'Business');
  protected readonly isPersonal = computed(() => this.playerKind() === 'Personal');
  /** Who the selected player can transfer with: businesses for Personal, Personal for a business. */
  protected readonly counterparts = computed(() => {
    const wanted = this.isPersonal() ? 'Business' : 'Personal';
    return this.session.entities().filter((e) => e.kind === wanted);
  });
  protected readonly owed = computed(() => owedCents(this.transfers(), this.playerKind()));
  protected readonly rate = computed(() => rateOn(this.rates(), this.on()));
  protected readonly milesTenths = computed(() => parseMilesTenths(this.miles()));
  protected readonly mileageAmount = computed(() => {
    const tenths = this.milesTenths();
    const rate = this.rate();
    return tenths !== null && rate ? mileageCents(tenths, rate.centsPerMile) : null;
  });

  constructor() {
    effect(() => {
      const entity = this.session.activeEntity();
      this.refresh();
      untracked(() => {
        this.confirmingPaid.set(null);
        if (entity?.id !== this.loadedFor) {
          this.adding.set(false);
          this.editingRates.set(false);
        }
        this.loadedFor = entity?.id ?? null;
        if (entity) void this.load(entity.id);
      });
    });
  }

  private loadedFor: string | null = null;
  /** Drops transfers for a player that is no longer selected. */
  private readonly transfersLoad = new LatestRequest();

  private async load(entityId: string): Promise<void> {
    const isCurrent = this.transfersLoad.start();
    this.loading.set(true);
    this.error.set(null);
    try {
      const [list, rates] = await Promise.all([this.api.invoke(listTransfers, { entityId }), this.api.invoke(getMileageRates)]);
      if (!isCurrent()) return;
      this.transfers.set(list);
      this.rates.set(rates.rates);
      this.ratesAreDefault.set(rates.isDefault);
    } catch {
      if (isCurrent()) this.error.set('Could not load transfers.');
    } finally {
      if (isCurrent()) this.loading.set(false);
    }
  }

  private async reload(): Promise<void> {
    const entity = this.session.activeEntity();
    if (entity) await this.load(entity.id);
  }

  protected side(t: TransferResponse): number {
    return sideCents(t, this.playerKind());
  }

  protected withName(t: TransferResponse): string {
    const id = otherEntityId(t, this.playerKind());
    return this.session.entities().find((e) => e.id === id)?.name ?? this.session.term('anotherPlayer');
  }

  protected statusLabel(t: TransferResponse): string {
    if (t.status === 'Paid') return t.paidOn ? `paid ${formatDay(t.paidOn)}` : 'paid';
    return t.status === 'Owed' ? 'owed' : 'posted';
  }

  protected startAdd(): void {
    this.kind.set('OwnerContribution');
    this.withId.set(this.counterparts()[0]?.id ?? '');
    this.on.set(today());
    this.amount.set('');
    this.miles.set('');
    this.memo.set('');
    this.formError.set(null);
    this.adding.set(true);
  }

  protected async save(): Promise<void> {
    const entity = this.session.activeEntity();
    const other = this.withId();
    if (!entity || !other) return;

    const kind = this.kind();
    let amountCents: number | null = null;
    let miles: number | null = null;
    if (kind === 'Mileage') {
      const tenths = this.milesTenths();
      if (tenths === null) return this.formError.set('Enter the miles, like 12.5.');
      if (!this.rate()) return this.formError.set('No mileage rate applies on that day. Add one under Mileage rates.');
      miles = tenths / 10;
    } else {
      amountCents = parseDollars(this.amount());
      if (!amountCents) return this.formError.set('Enter an amount in dollars, like 250.00.');
    }
    if (!/^\d{4}-\d{2}-\d{2}$/.test(this.on())) return this.formError.set('Enter the day of the transfer.');

    const [businessEntityId, personalEntityId] = this.isPersonal() ? [other, entity.id] : [entity.id, other];
    this.busy.set(true);
    this.formError.set(null);
    try {
      await this.api.invoke(createTransfer, {
        body: { kind, businessEntityId, personalEntityId, on: this.on(), amountCents, miles, memo: this.memo().trim() || null },
      });
      this.adding.set(false);
      await this.reload();
      this.changed.emit();
    } catch (e: unknown) {
      this.formError.set(problemText(e, 'The API rejected the transfer. Check the fields and try again.'));
    } finally {
      this.busy.set(false);
    }
  }

  protected async markPaid(t: TransferResponse): Promise<void> {
    this.confirmingPaid.set(null);
    this.busy.set(true);
    this.error.set(null);
    try {
      await this.api.invoke(markTransferPaid, { id: t.id, body: { paidOn: null } });
      await this.reload();
      this.changed.emit();
    } catch (e: unknown) {
      this.error.set(problemText(e, 'Could not mark it paid.'));
    } finally {
      this.busy.set(false);
    }
  }

  protected startRates(): void {
    this.rateDrafts.set(this.rates().map((r) => ({ from: r.from, cents: String(r.centsPerMile) })));
    this.editingRates.set(true);
  }

  protected setRate(index: number, patch: Partial<RateDraft>): void {
    this.rateDrafts.update((ds) => ds.map((d, i) => (i === index ? { ...d, ...patch } : d)));
  }

  protected addRate(): void {
    this.rateDrafts.update((ds) => [...ds, { from: today(), cents: '' }]);
  }

  protected removeRate(index: number): void {
    this.rateDrafts.update((ds) => ds.filter((_, i) => i !== index));
  }

  protected async saveRates(): Promise<void> {
    const rates: MileageRate[] = [];
    for (const d of this.rateDrafts()) {
      const cents = parseRate(d.cents);
      if (cents === null || !/^\d{4}-\d{2}-\d{2}$/.test(d.from)) {
        this.error.set('Each rate needs a start day and whole cents per mile, from 1 to 1000.');
        return;
      }
      rates.push({ from: d.from, centsPerMile: cents });
    }
    this.busy.set(true);
    this.error.set(null);
    try {
      const saved = await this.api.invoke(updateMileageRates, { body: { rates } });
      this.rates.set(saved.rates);
      this.ratesAreDefault.set(saved.isDefault);
      this.editingRates.set(false);
    } catch (e: unknown) {
      this.error.set(problemText(e, 'Could not save the mileage rates.'));
    } finally {
      this.busy.set(false);
    }
  }
}

/** The first validation message or problem title from the API, else the fallback. */
function problemText(e: unknown, fallback: string): string {
  const err = (e as { error?: { title?: string; errors?: Record<string, string[]> } }).error;
  const first = err?.errors ? Object.values(err.errors)[0]?.[0] : undefined;
  return first ?? err?.title ?? fallback;
}
