import { Component, computed, effect, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { Api } from '../../api/api';
import { cancelSubscription } from '../../api/fn/subscriptions/cancel-subscription';
import { createSubscription } from '../../api/fn/subscriptions/create-subscription';
import { keepSubscription } from '../../api/fn/subscriptions/keep-subscription';
import { listSubscriptions } from '../../api/fn/subscriptions/list-subscriptions';
import { updateSubscription } from '../../api/fn/subscriptions/update-subscription';
import { BillingCycle } from '../../api/models/billing-cycle';
import { SubscriptionDetails } from '../../api/models/subscription-details';
import { SubscriptionResponse } from '../../api/models/subscription-response';
import { NAV } from '../../core/nav';
import { LatestRequest } from '../../core/latest';
import { SessionStore } from '../../core/session.store';
import { centsToInput, formatCents, formatDay, parseDollars, today } from './money';
import { monthlyByEntity } from './totals';

const CYCLES: readonly BillingCycle[] = ['Weekly', 'Monthly', 'Quarterly', 'Yearly'];
const ALL_KEY = 'coinop.lives.allPlayers';
const CYCLE_SHORT: Record<BillingCycle, string> = { Weekly: '/wk', Monthly: '/mo', Quarterly: '/qtr', Yearly: '/yr' };

/**
 * Lives (Subscriptions): every recurring charge for the selected player, or for all players at once.
 * The All view combines lists and dates only; money totals stay per player.
 */
@Component({
  selector: 'co-lives-page',
  imports: [ReactiveFormsModule],
  templateUrl: './lives.page.html',
})
export class LivesPage {
  private readonly api = inject(Api);
  private readonly fb = inject(FormBuilder);
  protected readonly session = inject(SessionStore);

  protected readonly item = NAV.find((n) => n.path === 'lives')!;
  protected readonly cycles = CYCLES;
  protected readonly cycleShort = CYCLE_SHORT;
  protected readonly formatCents = formatCents;
  protected readonly formatDay = formatDay;

  protected readonly subscriptions = signal<SubscriptionResponse[]>([]);
  protected readonly showCancelled = signal(false);
  /** All players at once, instead of the selected one. Remembered between visits. */
  protected readonly allPlayers = signal(localStorage.getItem(ALL_KEY) === 'true');
  /** True until the first list arrives, so counts are never read from an empty list. */
  protected readonly loading = signal(true);
  protected readonly error = signal<string | null>(null);

  /** null = form closed, 'new' = adding, otherwise the id being edited. */
  protected readonly editing = signal<string | 'new' | null>(null);
  protected readonly confirmingCancel = signal<string | null>(null);
  protected readonly saving = signal(false);
  protected readonly formError = signal<string | null>(null);

  protected readonly active = computed(() => this.subscriptions().filter((s) => s.status === 'Active'));
  protected readonly drained = computed(() => this.active().filter((s) => s.drained));
  protected readonly monthlyTotal = computed(() => this.active().reduce((sum, s) => sum + s.monthlyCostCents, 0));
  /** One monthly total per player for the All view. Never summed across players. */
  protected readonly perPlayer = computed(() => monthlyByEntity(this.session.entities(), this.subscriptions()));
  private readonly entityById = computed(() => new Map(this.session.entities().map((e) => [e.id, e])));

  protected readonly form = this.fb.nonNullable.group({
    vendor: ['', [Validators.required, Validators.maxLength(100)]],
    plan: ['', Validators.maxLength(100)],
    price: ['', Validators.required],
    billingCycle: ['Monthly' as BillingCycle, Validators.required],
    nextBillDate: [today(), Validators.required],
    lastUsedOn: [''],
    entityId: [''],
  });

  constructor() {
    effect(() => localStorage.setItem(ALL_KEY, String(this.allPlayers())));
    // Reload whenever the player or the All view changes, or cancelled ones are shown or hidden.
    effect(() => {
      const entity = this.session.activeEntity();
      const all = this.allPlayers();
      const includeCancelled = this.showCancelled();
      if (entity) void this.load(all ? null : entity.id, includeCancelled);
    });
  }

  /** Drops subscriptions for a player or view that is no longer selected. */
  private readonly subscriptionsLoad = new LatestRequest();

  /** entityId null = every player on the account. */
  private async load(entityId: string | null, includeCancelled: boolean): Promise<void> {
    const isCurrent = this.subscriptionsLoad.start();
    this.loading.set(true);
    this.error.set(null);
    try {
      const list = await this.api.invoke(listSubscriptions, entityId ? { entityId, includeCancelled } : { includeCancelled });
      if (isCurrent()) this.subscriptions.set(list);
    } catch {
      if (isCurrent()) this.error.set('Could not load subscriptions.');
    } finally {
      if (isCurrent()) this.loading.set(false);
    }
  }

  private reload(): Promise<void> {
    const entity = this.session.activeEntity();
    return entity ? this.load(this.allPlayers() ? null : entity.id, this.showCancelled()) : Promise.resolve();
  }

  protected playerName(entityId: string): string {
    return this.entityById().get(entityId)?.name ?? this.session.term('unknownPlayer');
  }

  protected startAdd(): void {
    this.form.reset({
      vendor: '',
      plan: '',
      price: '',
      billingCycle: 'Monthly',
      nextBillDate: today(),
      lastUsedOn: '',
      entityId: this.session.activeEntity()?.id ?? '',
    });
    this.formError.set(null);
    this.editing.set('new');
  }

  protected startEdit(s: SubscriptionResponse): void {
    this.form.reset({
      vendor: s.vendor,
      plan: s.plan ?? '',
      price: centsToInput(s.priceCents),
      billingCycle: s.billingCycle,
      nextBillDate: s.nextBillDate,
      lastUsedOn: s.lastUsedOn ?? '',
      entityId: s.entityId,
    });
    this.formError.set(null);
    this.editing.set(s.id);
  }

  protected closeForm(): void {
    this.editing.set(null);
  }

  protected async save(): Promise<void> {
    const editing = this.editing();
    if (!editing) return;

    const v = this.form.getRawValue();
    const priceCents = parseDollars(v.price);
    if (this.form.invalid || priceCents === null) {
      this.form.markAllAsTouched();
      this.formError.set(priceCents === null && v.price ? 'Enter the price as dollars and cents, like 12.99.' : 'Fill in the required fields.');
      return;
    }

    const details: SubscriptionDetails = {
      vendor: v.vendor.trim(),
      plan: v.plan.trim() || null,
      priceCents,
      billingCycle: v.billingCycle,
      nextBillDate: v.nextBillDate,
      lastUsedOn: v.lastUsedOn || null,
    };

    this.saving.set(true);
    this.formError.set(null);
    try {
      if (editing === 'new') {
        // In the All view the form names the player; otherwise it is the selected one.
        const entityId = this.allPlayers() ? v.entityId : this.session.activeEntity()?.id;
        if (!entityId) return;
        await this.api.invoke(createSubscription, { body: { entityId, details } });
      } else {
        await this.api.invoke(updateSubscription, { id: editing, body: details });
      }
      this.editing.set(null);
      await this.reload();
    } catch {
      this.formError.set('The API rejected the subscription. Check the fields and try again.');
    } finally {
      this.saving.set(false);
    }
  }

  protected async cancel(s: SubscriptionResponse): Promise<void> {
    this.confirmingCancel.set(null);
    try {
      await this.api.invoke(cancelSubscription, { id: s.id });
      if (this.editing() === s.id) this.editing.set(null);
      await this.reload();
    } catch {
      this.error.set(`Could not cancel ${s.vendor}.`);
    }
  }

  /** Review of a drained life: keep it, and the 60-day clock starts again. */
  protected async keep(s: SubscriptionResponse): Promise<void> {
    try {
      await this.api.invoke(keepSubscription, { id: s.id });
      await this.reload();
    } catch {
      this.error.set(`Could not keep ${s.vendor}.`);
    }
  }

  protected invalid(name: keyof typeof this.form.controls): boolean {
    const control = this.form.controls[name];
    return control.invalid && control.touched;
  }
}
