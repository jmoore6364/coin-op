import { Component, computed, effect, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { Api } from '../../api/api';
import { closeAccount } from '../../api/fn/ledger/close-account';
import { createAccount } from '../../api/fn/ledger/create-account';
import { listAccounts } from '../../api/fn/ledger/list-accounts';
import { reopenAccount } from '../../api/fn/ledger/reopen-account';
import { updateAccount } from '../../api/fn/ledger/update-account';
import { AccountDetails } from '../../api/models/account-details';
import { AccountKind } from '../../api/models/account-kind';
import { AccountResponse } from '../../api/models/account-response';
import { NAV } from '../../core/nav';
import { LatestRequest } from '../../core/latest';
import { SessionStore } from '../../core/session.store';
import { AccountPeriods } from './account-periods';
import { KIND_LABEL, KINDS, masked, parseLast4 } from './accounts';
import { StatementImport } from './statement-import';
import { TransactionList } from './transaction-list';
import { TransferList } from './transfer-list';
import { LedgerExportPanel } from './ledger-export.panel';

/**
 * Coins (Money): the bank and card accounts of the selected player, then its transactions and category totals. Always one player at a time:
 * money never mixes between entities, so there is no All view here.
 */
@Component({
  selector: 'co-coins-page',
  imports: [ReactiveFormsModule, AccountPeriods, StatementImport, TransactionList, TransferList, LedgerExportPanel],
  templateUrl: './coins.page.html',
})
export class CoinsPage {
  private readonly api = inject(Api);
  private readonly fb = inject(FormBuilder);
  protected readonly session = inject(SessionStore);

  protected readonly item = NAV.find((n) => n.path === 'coins')!;
  protected readonly kinds = KINDS;
  protected readonly kindLabel = KIND_LABEL;
  protected readonly masked = masked;

  protected readonly accounts = signal<AccountResponse[]>([]);
  protected readonly showClosed = signal(false);
  protected readonly loading = signal(false);
  protected readonly error = signal<string | null>(null);

  /** null = form closed, 'new' = adding, otherwise the id being edited. */
  protected readonly editing = signal<string | 'new' | null>(null);
  protected readonly confirmingClose = signal<string | null>(null);
  /** The account a statement is being imported into. */
  protected readonly importingId = signal<string | null>(null);
  protected readonly importing = computed(() => this.open().find((a) => a.id === this.importingId()) ?? null);
  /** The account whose months are being reconciled. */
  protected readonly reconcilingId = signal<string | null>(null);
  protected readonly reconciling = computed(() => this.accounts().find((a) => a.id === this.reconcilingId()) ?? null);
  /** Bumped after an import so the transactions reload. */
  protected readonly imports = signal(0);
  /** Bumped when a transfer is recorded or paid: the transactions reload (the transfer list reloads itself). */
  protected readonly transferChanges = signal(0);
  /** Bumped when a charge becomes a reimbursement: the transfers reload (the transaction list reloads itself). */
  protected readonly chargeChanges = signal(0);
  protected readonly saving = signal(false);
  protected readonly formError = signal<string | null>(null);

  protected readonly open = computed(() => this.accounts().filter((a) => a.status === 'Open'));
  protected readonly countOf = (kind: AccountKind) => this.open().filter((a) => a.kind === kind).length;

  protected readonly form = this.fb.nonNullable.group({
    name: ['', [Validators.required, Validators.maxLength(60)]],
    kind: ['Checking' as AccountKind, Validators.required],
    institution: ['', Validators.maxLength(80)],
    last4: ['', Validators.required],
  });

  constructor() {
    // A form left open belongs to the previous player.
    effect(() => {
      this.session.activeEntity();
      this.editing.set(null);
      this.confirmingClose.set(null);
      this.importingId.set(null);
      this.reconcilingId.set(null);
    });
    effect(() => {
      const entity = this.session.activeEntity();
      const includeClosed = this.showClosed();
      if (entity) void this.load(entity.id, includeClosed);
    });
  }

  /** Drops accounts for a player or filter that is no longer selected. */
  private readonly accountsLoad = new LatestRequest();

  private async load(entityId: string, includeClosed: boolean): Promise<void> {
    const isCurrent = this.accountsLoad.start();
    this.loading.set(true);
    this.error.set(null);
    try {
      const accounts = await this.api.invoke(listAccounts, { entityId, includeClosed });
      if (isCurrent()) this.accounts.set(accounts);
    } catch {
      if (isCurrent()) this.error.set('Could not load accounts.');
    } finally {
      if (isCurrent()) this.loading.set(false);
    }
  }

  private reload(): Promise<void> {
    const entity = this.session.activeEntity();
    return entity ? this.load(entity.id, this.showClosed()) : Promise.resolve();
  }

  protected startAdd(): void {
    this.form.reset({ name: '', kind: 'Checking', institution: '', last4: '' });
    this.formError.set(null);
    this.editing.set('new');
  }

  protected startEdit(a: AccountResponse): void {
    this.form.reset({ name: a.name, kind: a.kind, institution: a.institution ?? '', last4: a.last4 });
    this.formError.set(null);
    this.editing.set(a.id);
  }

  protected closeForm(): void {
    this.editing.set(null);
  }

  protected async save(): Promise<void> {
    const entity = this.session.activeEntity();
    const editing = this.editing();
    if (!entity || !editing) return;

    const v = this.form.getRawValue();
    const last4 = parseLast4(v.last4);
    if (this.form.invalid || last4 === null) {
      this.form.markAllAsTouched();
      // Never keep part of a longer number: clear the field so it isn't left on screen either.
      if (v.last4 && last4 === null) this.form.controls.last4.setValue('');
      this.formError.set(v.last4 && last4 === null ? 'Enter only the last four digits of the account number.' : 'Fill in the required fields.');
      return;
    }

    const details: AccountDetails = { name: v.name.trim(), kind: v.kind, institution: v.institution.trim() || null, last4 };

    this.saving.set(true);
    this.formError.set(null);
    try {
      if (editing === 'new') {
        await this.api.invoke(createAccount, { body: { entityId: entity.id, details } });
      } else {
        await this.api.invoke(updateAccount, { id: editing, body: details });
      }
      this.editing.set(null);
      await this.reload();
    } catch (e: unknown) {
      this.formError.set(
        (e as { status?: number }).status === 409
          ? `${entity.name} already has a ${KIND_LABEL[v.kind].toLowerCase()} account ending in ${last4}.`
          : 'The API rejected the account. Check the fields and try again.',
      );
    } finally {
      this.saving.set(false);
    }
  }

  protected async close(a: AccountResponse): Promise<void> {
    this.confirmingClose.set(null);
    try {
      await this.api.invoke(closeAccount, { id: a.id });
      if (this.editing() === a.id) this.editing.set(null);
      await this.reload();
    } catch {
      this.error.set(`Could not close ${a.name}.`);
    }
  }

  protected async reopen(a: AccountResponse): Promise<void> {
    try {
      await this.api.invoke(reopenAccount, { id: a.id });
      await this.reload();
    } catch {
      this.error.set(`Could not reopen ${a.name}.`);
    }
  }

  protected invalid(name: keyof typeof this.form.controls): boolean {
    const control = this.form.controls[name];
    return control.invalid && control.touched;
  }
}
