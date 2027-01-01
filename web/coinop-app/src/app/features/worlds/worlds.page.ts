import { Component, computed, effect, inject, signal } from '@angular/core';
import { FormBuilder, ReactiveFormsModule, Validators } from '@angular/forms';
import { Api } from '../../api/api';
import { changeContractRate } from '../../api/fn/clients/change-contract-rate';
import { createClient } from '../../api/fn/clients/create-client';
import { deleteClient } from '../../api/fn/clients/delete-client';
import { draftContract } from '../../api/fn/clients/draft-contract';
import { endContract } from '../../api/fn/clients/end-contract';
import { listClientContracts } from '../../api/fn/clients/list-client-contracts';
import { listClients } from '../../api/fn/clients/list-clients';
import { listExpectedPayments } from '../../api/fn/clients/list-expected-payments';
import { listUnmatchedDeposits } from '../../api/fn/clients/list-unmatched-deposits';
import { matchExpectedPayment } from '../../api/fn/clients/match-expected-payment';
import { unmatchPayment } from '../../api/fn/clients/unmatch-payment';
import { setExpectedPaymentInvoice } from '../../api/fn/clients/set-expected-payment-invoice';
import { waiveExpectedPayment } from '../../api/fn/clients/waive-expected-payment';
import { renewContract } from '../../api/fn/clients/renew-contract';
import { signContract } from '../../api/fn/clients/sign-contract';
import { updateClient } from '../../api/fn/clients/update-client';
import { ClientResponse } from '../../api/models/client-response';
import { ContractResponse } from '../../api/models/contract-response';
import { DepositResponse } from '../../api/models/deposit-response';
import { ExpectedPaymentResponse } from '../../api/models/expected-payment-response';
import { ExpectedPaymentStatus } from '../../api/models/expected-payment-status';
import { ReceivedDepositResponse } from '../../api/models/received-deposit-response';
import { LatestRequest } from '../../core/latest';
import { NAV } from '../../core/nav';
import { SessionStore } from '../../core/session.store';
import { centsToInput, formatCents, formatDay, parseDollars, today } from '../lives/money';
import { ClientProgress } from './client-progress';
import { ClientRequirements } from './client-requirements';
import { MatchPayments } from './match-payments';
import { RenewalCalendar } from './renewal-calendar';
import { TermsEditor, termsGroup, TermsGroup } from './terms-editor';
import {
  buildTerms,
  dayAfter,
  depositLabel,
  emptyTerms,
  historyLabel,
  parsePayerNames,
  PAYMENT_PILL,
  PAYMENT_STATUSES,
  paymentAmountLabel,
  paymentOpen,
  problemText,
  receivedLabel,
  STATUS_PILL,
  termLabel,
  termsLabel,
  termsToInput,
  yearAfter,
} from './worlds';

export type ContractAction = 'sign' | 'rate' | 'renew' | 'end';

/** What is being asked about one expected payment. */
export type PaymentAction =
  | { payment: ExpectedPaymentResponse; kind: 'invoice' }
  | { payment: ExpectedPaymentResponse; kind: 'waive' }
  | { payment: ExpectedPaymentResponse; kind: 'match' }
  | { payment: ExpectedPaymentResponse; kind: 'unmatch'; match: ReceivedDepositResponse };

const ACTION_TITLE: Record<ContractAction, string> = { sign: 'Sign', rate: 'New terms for', renew: 'Renew', end: 'End' };
const ACTION_YES: Record<ContractAction, string> = { sign: 'Yes, sign', rate: 'Yes, change terms', renew: 'Yes, renew', end: 'Yes, end' };
const ACTION_DATE: Record<ContractAction, string> = { sign: 'Signed on', rate: 'New terms from', renew: 'New end date', end: 'Ended on' };

/**
 * Worlds (Clients, #38): the selected player's clients, and each client's contracts. A contract is drafted, signed, given new
 * terms, renewed and ended; every step asks first in a panel on the page, and the history shows each one. A contract's
 * expected payments (#39) show on request, with their status; one not settled takes its invoiced amount or is waived.
 * Match payments (#40) shows the deposits that may be expected payments, to confirm or reject; a payment can also be
 * matched to a chosen deposit by hand, and a match undone. An open client shows its income received against expected
 * (#41), and the renewal calendar shows the player's contract ends and milestones for the next 12 months. An open client
 * also lists its requirements (#42), the documents it asks for, whose dates become Levels deadlines.
 */
@Component({
  selector: 'co-worlds-page',
  imports: [ReactiveFormsModule, TermsEditor, MatchPayments, ClientProgress, ClientRequirements, RenewalCalendar],
  templateUrl: './worlds.page.html',
})
export class WorldsPage {
  private readonly api = inject(Api);
  private readonly fb = inject(FormBuilder);
  protected readonly session = inject(SessionStore);

  protected readonly item = NAV.find((n) => n.path === 'worlds')!;
  protected readonly formatDay = formatDay;
  protected readonly dayAfter = dayAfter;
  protected readonly formatCents = formatCents;
  protected readonly termsLabel = termsLabel;
  protected readonly termLabel = termLabel;
  protected readonly historyLabel = historyLabel;
  protected readonly statusPill = STATUS_PILL;
  protected readonly actionTitle = ACTION_TITLE;
  protected readonly actionYes = ACTION_YES;
  protected readonly actionDate = ACTION_DATE;
  protected readonly paymentPill = PAYMENT_PILL;
  protected readonly paymentStatuses = PAYMENT_STATUSES;
  protected readonly paymentAmountLabel = paymentAmountLabel;
  protected readonly paymentOpen = paymentOpen;
  protected readonly receivedLabel = receivedLabel;
  protected readonly depositLabel = depositLabel;

  /** Whether the match payments view is open. */
  protected readonly matching = signal(false);
  /** Bumped after a match or unmatch by hand, so the open match payments view loads its suggestions again. */
  protected readonly matchesVersion = signal(0);
  /** Whether the renewal calendar (#41) is open. */
  protected readonly calendarOpen = signal(false);
  /** Bumped after anything that moves the income figures or the calendar, so they load again. */
  protected readonly figuresVersion = signal(0);

  protected readonly clients = signal<ClientResponse[]>([]);
  protected readonly loadingClients = signal(true);
  protected readonly selectedId = signal<string | null>(null);
  protected readonly selected = computed(() => this.clients().find((c) => c.id === this.selectedId()) ?? null);
  protected readonly contracts = signal<ContractResponse[]>([]);
  protected readonly loadingContracts = signal(false);

  protected readonly error = signal<string | null>(null);
  protected readonly notice = signal<string | null>(null);
  protected readonly saving = signal(false);
  protected readonly busy = signal<string | null>(null);

  /** The client form: null = closed, 'new' = adding, otherwise the id being edited. */
  protected readonly editingClient = signal<string | 'new' | null>(null);
  protected readonly clientError = signal<string | null>(null);
  protected readonly confirmingDelete = signal<string | null>(null);
  protected readonly clientForm = this.fb.nonNullable.group({
    name: ['', [Validators.required, Validators.maxLength(120)]],
    payerNames: [''],
    contactNotes: ['', Validators.maxLength(2000)],
  });

  /** The draft form, open or not, and the terms it and the action panel edit (only one of them is open at a time). */
  protected readonly drafting = signal(false);
  protected readonly contractError = signal<string | null>(null);
  protected readonly contractForm = this.fb.nonNullable.group({
    title: ['', [Validators.required, Validators.maxLength(120)]],
    startDate: [today(), Validators.required],
    endDate: [''],
  });
  protected readonly terms = signal<TermsGroup>(termsGroup(this.fb, emptyTerms()));

  /** The step being asked about: sign, new terms, renew or end one contract. */
  protected readonly action = signal<{ contract: ContractResponse; kind: ContractAction } | null>(null);
  protected readonly actionError = signal<string | null>(null);
  protected readonly actionForm = this.fb.nonNullable.group({ date: [today(), Validators.required], reason: [''], changeTerms: [false] });

  /** The contract whose history is shown. */
  protected readonly historyId = signal<string | null>(null);
  protected readonly historyOf = computed(() => this.contracts().find((c) => c.id === this.historyId()) ?? null);

  /** The contract whose expected payments are shown, the status they are filtered by ('' = all), and the rows. */
  protected readonly paymentsId = signal<string | null>(null);
  protected readonly paymentsOf = computed(() => this.contracts().find((c) => c.id === this.paymentsId()) ?? null);
  protected readonly paymentStatus = signal<ExpectedPaymentStatus | ''>('');
  protected readonly payments = signal<ExpectedPaymentResponse[]>([]);
  protected readonly loadingPayments = signal(false);
  protected readonly paymentsError = signal<string | null>(null);
  /** The payment being asked about: set its invoiced amount, waive it, match a deposit to it, or undo one match. */
  protected readonly paymentAction = signal<PaymentAction | null>(null);
  protected readonly paymentForm = this.fb.nonNullable.group({
    amount: [''],
    invoiceNumber: ['', Validators.maxLength(40)],
    deposit: [''],
    partial: [false],
  });
  /** The player's deposits not matched yet, offered when matching by hand. */
  protected readonly deposits = signal<DepositResponse[]>([]);
  protected readonly loadingDeposits = signal(false);

  private readonly clientsLoad = new LatestRequest();
  private readonly paymentsLoad = new LatestRequest();
  private readonly contractsLoad = new LatestRequest();
  private readonly depositsLoad = new LatestRequest();
  private lastEntity = '';

  constructor() {
    effect(() => {
      const entity = this.session.activeEntity();
      if (entity) void this.loadClients(entity.id);
    });
  }

  private async loadClients(entityId: string): Promise<void> {
    const isCurrent = this.clientsLoad.start();
    if (entityId !== this.lastEntity) {
      // Another player's clients, contracts and open forms never stay up.
      this.lastEntity = entityId;
      this.clients.set([]);
      this.closeClient();
      this.editingClient.set(null);
      this.confirmingDelete.set(null);
      this.notice.set(null);
      this.deposits.set([]);
    }
    this.loadingClients.set(true);
    this.error.set(null);
    try {
      const list = await this.api.invoke(listClients, { entityId });
      if (isCurrent()) this.clients.set(list);
    } catch {
      if (isCurrent()) this.error.set('Could not load clients.');
    } finally {
      if (isCurrent()) this.loadingClients.set(false);
    }
  }

  private async loadContracts(entityId: string, clientId: string): Promise<void> {
    const isCurrent = this.contractsLoad.start();
    this.loadingContracts.set(true);
    try {
      const list = await this.api.invoke(listClientContracts, { clientId, entityId });
      if (isCurrent()) this.contracts.set(list);
    } catch {
      if (isCurrent()) this.error.set('Could not load contracts.');
    } finally {
      if (isCurrent()) this.loadingContracts.set(false);
    }
  }

  /** Loads the shown contract's expected payments with the chosen status; rows of another contract or filter never stay up. */
  private async loadPayments(entityId: string, contractId: string, keepRows = false): Promise<void> {
    const isCurrent = this.paymentsLoad.start();
    if (!keepRows) this.payments.set([]);
    this.loadingPayments.set(true);
    this.paymentsError.set(null);
    try {
      const status = this.paymentStatus() || undefined;
      const list = await this.api.invoke(listExpectedPayments, { entityId, contractId, status });
      if (isCurrent()) this.payments.set(list);
    } catch {
      if (isCurrent()) this.paymentsError.set('Could not load expected payments.');
    } finally {
      if (isCurrent()) this.loadingPayments.set(false);
    }
  }

  /** Reloads the clients (their contract counts), the open client's contracts and the shown expected payments. */
  private async reload(): Promise<void> {
    const entity = this.session.activeEntity();
    if (!entity) return;
    const client = this.selectedId();
    const payments = this.paymentsId();
    this.bumpFigures();
    await Promise.all([
      this.loadClients(entity.id),
      client ? this.loadContracts(entity.id, client) : Promise.resolve(),
      payments ? this.loadPayments(entity.id, payments, true) : Promise.resolve(),
    ]);
  }

  /** Whether the player is still the one a request was made for (the switcher may have moved on while it ran). */
  private isActive(entityId: string): boolean {
    return this.session.activeEntity()?.id === entityId;
  }

  protected openClient(c: ClientResponse): void {
    if (this.selectedId() === c.id) return;
    this.closeClient();
    this.selectedId.set(c.id);
    void this.loadContracts(c.entityId, c.id);
  }

  protected closeClient(): void {
    // A late answer for the client being closed is dropped.
    this.contractsLoad.start();
    this.selectedId.set(null);
    this.contracts.set([]);
    this.loadingContracts.set(false);
    this.drafting.set(false);
    this.action.set(null);
    this.historyId.set(null);
    this.closePayments();
  }

  // Clients

  protected startAddClient(): void {
    this.clientForm.reset({ name: '', payerNames: '', contactNotes: '' });
    this.clientError.set(null);
    this.editingClient.set('new');
  }

  protected startEditClient(c: ClientResponse): void {
    this.clientForm.reset({ name: c.name, payerNames: c.payerNames.join('\n'), contactNotes: c.contactNotes ?? '' });
    this.clientError.set(null);
    this.editingClient.set(c.id);
  }

  protected async saveClient(): Promise<void> {
    const editing = this.editingClient();
    const entityId = this.session.activeEntity()?.id;
    if (!editing || !entityId) return;
    const v = this.clientForm.getRawValue();
    if (this.clientForm.invalid || !v.name.trim()) {
      this.clientForm.markAllAsTouched();
      this.clientError.set('Fill in the name.');
      return;
    }
    const body = { name: v.name.trim(), payerNames: parsePayerNames(v.payerNames), contactNotes: v.contactNotes.trim() || null };
    this.saving.set(true);
    this.clientError.set(null);
    try {
      const saved =
        editing === 'new'
          ? await this.api.invoke(createClient, { entityId, body })
          : await this.api.invoke(updateClient, { id: editing, entityId, body });
      // The answer belongs to the player it was saved for: another player's page stays as it is.
      if (!this.isActive(entityId)) return;
      this.editingClient.set(null);
      this.notice.set(editing === 'new' ? `Added ${saved.name}.` : `Saved ${saved.name}.`);
      await this.reload();
      if (editing === 'new' && this.isActive(entityId)) this.openClient(saved);
    } catch (e) {
      if (!this.isActive(entityId)) return;
      this.clientError.set(problemText(e, 'The API rejected the client. Check the fields and try again.'));
    } finally {
      this.saving.set(false);
    }
  }

  protected async deleteClient(c: ClientResponse): Promise<void> {
    this.confirmingDelete.set(null);
    this.busy.set(c.id);
    this.error.set(null);
    try {
      await this.api.invoke(deleteClient, { id: c.id, entityId: c.entityId });
      if (!this.isActive(c.entityId)) return;
      if (this.selectedId() === c.id) this.closeClient();
      if (this.editingClient() === c.id) this.editingClient.set(null);
      this.notice.set(`Deleted ${c.name}.`);
      await this.reload();
    } catch (e) {
      if (!this.isActive(c.entityId)) return;
      this.error.set(problemText(e, `Could not delete ${c.name}.`));
    } finally {
      this.busy.set(null);
    }
  }

  // Contracts

  protected startDraft(): void {
    this.action.set(null);
    this.contractForm.reset({ title: '', startDate: today(), endDate: '' });
    this.terms.set(termsGroup(this.fb, emptyTerms()));
    this.contractError.set(null);
    this.drafting.set(true);
  }

  protected async saveDraft(): Promise<void> {
    const client = this.selected();
    if (!client) return;
    const v = this.contractForm.getRawValue();
    if (this.contractForm.invalid || !v.title.trim()) {
      this.contractForm.markAllAsTouched();
      this.contractError.set('Fill in the title and the start date.');
      return;
    }
    const built = buildTerms(this.terms().getRawValue());
    if ('error' in built) {
      this.contractError.set(built.error);
      return;
    }
    this.saving.set(true);
    this.contractError.set(null);
    try {
      const body = { title: v.title.trim(), startDate: v.startDate, endDate: v.endDate || null, terms: built.terms };
      const saved = await this.api.invoke(draftContract, { clientId: client.id, entityId: client.entityId, body });
      if (!this.isActive(client.entityId)) return;
      this.drafting.set(false);
      this.notice.set(`Drafted ${saved.title}.`);
      await this.reload();
    } catch (e) {
      if (!this.isActive(client.entityId)) return;
      this.contractError.set(problemText(e, 'The API rejected the contract. Check the fields and try again.'));
    } finally {
      this.saving.set(false);
    }
  }

  protected ask(contract: ContractResponse, kind: ContractAction): void {
    this.drafting.set(false);
    const date = kind === 'renew' && contract.endDate ? yearAfter(contract.endDate) : today();
    this.actionForm.reset({ date, reason: '', changeTerms: false });
    this.terms.set(termsGroup(this.fb, termsToInput(contract.terms)));
    this.actionError.set(null);
    this.action.set({ contract, kind });
  }

  /** Whether the action panel edits terms: always for new terms, when asked for on a renewal. */
  protected editsTerms(kind: ContractAction): boolean {
    return kind === 'rate' || (kind === 'renew' && this.actionForm.controls.changeTerms.value);
  }

  protected async confirm(): Promise<void> {
    const a = this.action();
    if (!a) return;
    const { contract, kind } = a;
    const v = this.actionForm.getRawValue();
    if (!v.date) {
      this.actionError.set(`Fill in ${ACTION_DATE[kind].toLowerCase()}.`);
      return;
    }
    if (kind === 'end' && !v.reason.trim()) {
      this.actionError.set('Say why it ended.');
      return;
    }
    let terms = null;
    if (this.editsTerms(kind)) {
      const built = buildTerms(this.terms().getRawValue());
      if ('error' in built) {
        this.actionError.set(built.error);
        return;
      }
      terms = built.terms;
    }

    const params = { id: contract.id, entityId: contract.entityId };
    this.saving.set(true);
    this.actionError.set(null);
    try {
      let notice: string;
      switch (kind) {
        case 'sign':
          await this.api.invoke(signContract, { ...params, body: { signedOn: v.date } });
          notice = `Signed ${contract.title}.`;
          break;
        case 'rate':
          await this.api.invoke(changeContractRate, { ...params, body: { effectiveOn: v.date, terms: terms! } });
          notice = `New terms for ${contract.title} from ${formatDay(v.date)}.`;
          break;
        case 'renew':
          await this.api.invoke(renewContract, { ...params, body: { newEndDate: v.date, terms } });
          notice = `Renewed ${contract.title} to ${formatDay(v.date)}.`;
          break;
        case 'end':
          await this.api.invoke(endContract, { ...params, body: { endedOn: v.date, reason: v.reason.trim() } });
          notice = `Ended ${contract.title}.`;
          break;
      }
      if (!this.isActive(contract.entityId)) return;
      this.notice.set(notice);
      this.action.set(null);
      await this.reload();
    } catch (e) {
      if (!this.isActive(contract.entityId)) return;
      this.actionError.set(problemText(e, `Could not update ${contract.title}.`));
    } finally {
      this.saving.set(false);
    }
  }

  protected toggleHistory(c: ContractResponse): void {
    this.historyId.set(this.historyId() === c.id ? null : c.id);
  }

  // Expected payments

  protected togglePayments(c: ContractResponse): void {
    if (this.paymentsId() === c.id) {
      this.closePayments();
      return;
    }
    this.closePayments();
    this.paymentsId.set(c.id);
    void this.loadPayments(c.entityId, c.id);
  }

  private closePayments(): void {
    // A late answer for the payments being closed is dropped.
    this.paymentsLoad.start();
    this.paymentsId.set(null);
    this.payments.set([]);
    this.loadingPayments.set(false);
    this.paymentsError.set(null);
    this.paymentStatus.set('');
    this.paymentAction.set(null);
  }

  protected filterPayments(status: string): void {
    const c = this.paymentsOf();
    this.paymentStatus.set(status as ExpectedPaymentStatus | '');
    this.paymentAction.set(null);
    if (c) void this.loadPayments(c.entityId, c.id);
  }

  protected askPayment(payment: ExpectedPaymentResponse, kind: 'invoice' | 'waive' | 'match'): void {
    this.paymentForm.reset({
      amount: payment.amountCents > 0 ? centsToInput(payment.amountCents) : '',
      invoiceNumber: payment.invoiceNumber ?? '',
      deposit: '',
      partial: false,
    });
    this.paymentsError.set(null);
    this.paymentAction.set({ payment, kind } as PaymentAction);
    if (kind === 'match') void this.loadDeposits(payment.entityId);
  }

  protected askUnmatch(payment: ExpectedPaymentResponse, match: ReceivedDepositResponse): void {
    this.paymentsError.set(null);
    this.paymentAction.set({ payment, kind: 'unmatch', match });
  }

  /** The player's unmatched deposits, newest first; another player's never stay up. */
  private async loadDeposits(entityId: string): Promise<void> {
    const isCurrent = this.depositsLoad.start();
    this.deposits.set([]);
    this.loadingDeposits.set(true);
    try {
      const list = await this.api.invoke(listUnmatchedDeposits, { entityId });
      if (isCurrent() && this.isActive(entityId)) this.deposits.set(list);
    } catch {
      if (isCurrent()) this.paymentsError.set('Could not load the deposits.');
    } finally {
      if (isCurrent()) this.loadingDeposits.set(false);
    }
  }

  /** "Received 1 deposit…" lines under a payment: what it received and from which deposit. */
  protected matchLabel(m: ReceivedDepositResponse): string {
    return `${m.partial ? 'Part' : 'Paid'}: ${m.description || 'Deposit'}, ${formatCents(m.amountCents)} on ${formatDay(m.receivedOn)}`;
  }

  protected readonly paymentActionYes: Record<'invoice' | 'waive' | 'match' | 'unmatch', string> = {
    invoice: 'Yes, save',
    waive: 'Yes, waive',
    match: 'Yes, match',
    unmatch: 'Yes, unmatch',
  };

  /** The panel's name: "Invoiced amount for …", "Waive …", "Match a deposit to …", "Unmatch … from …". */
  protected paymentActionTitle(pa: PaymentAction): string {
    switch (pa.kind) {
      case 'invoice':
        return `Invoiced amount for ${pa.payment.label}`;
      case 'waive':
        return `Waive ${pa.payment.label}`;
      case 'match':
        return `Match a deposit to ${pa.payment.label}`;
      default:
        return `Unmatch ${pa.match.description || 'deposit'} from ${pa.payment.label}`;
    }
  }

  private bumpFigures(): void {
    this.figuresVersion.update((v) => v + 1);
  }

  /** A deposit was matched in the match payments view: the shown payments and the figures follow. */
  protected onMatched(): void {
    this.bumpFigures();
    const entity = this.session.activeEntity();
    const payments = this.paymentsId();
    if (entity && payments) void this.loadPayments(entity.id, payments, true);
  }

  protected async confirmPayment(): Promise<void> {
    const a = this.paymentAction();
    if (!a) return;
    if (a.kind === 'match' || a.kind === 'unmatch') {
      await this.confirmMatch(a);
      return;
    }
    const { payment, kind } = a;
    const params = { id: payment.id, entityId: payment.entityId };
    let body = null;
    if (kind === 'invoice') {
      const v = this.paymentForm.getRawValue();
      const amount = parseDollars(v.amount);
      if (amount === null || amount <= 0) {
        this.paymentsError.set('Enter the invoiced amount.');
        return;
      }
      body = { amountCents: amount, invoiceNumber: v.invoiceNumber.trim() || null };
    }
    this.saving.set(true);
    this.paymentsError.set(null);
    try {
      if (body) await this.api.invoke(setExpectedPaymentInvoice, { ...params, body });
      else await this.api.invoke(waiveExpectedPayment, params);
      if (!this.isActive(payment.entityId)) return;
      this.paymentAction.set(null);
      this.notice.set(kind === 'invoice' ? `Saved the invoiced amount for ${payment.label}.` : `Waived ${payment.label}.`);
      this.bumpFigures();
      if (this.paymentsId() === payment.contractId) void this.loadPayments(payment.entityId, payment.contractId, true);
    } catch (e) {
      if (!this.isActive(payment.entityId)) return;
      this.paymentsError.set(problemText(e, `Could not update ${payment.label}.`));
    } finally {
      this.saving.set(false);
    }
  }

  private async confirmMatch(a: Extract<PaymentAction, { kind: 'match' | 'unmatch' }>): Promise<void> {
    const { payment } = a;
    const v = this.paymentForm.getRawValue();
    const deposit = this.deposits().find((d) => d.transactionId === v.deposit);
    if (a.kind === 'match' && !deposit) {
      this.paymentsError.set('Pick the deposit that paid it.');
      return;
    }
    this.saving.set(true);
    this.paymentsError.set(null);
    try {
      let notice: string;
      if (a.kind === 'match') {
        await this.api.invoke(matchExpectedPayment, {
          id: payment.id,
          entityId: payment.entityId,
          body: { transactionId: deposit!.transactionId, partial: v.partial },
        });
        notice = `Matched ${deposit!.description || 'the deposit'} (${formatCents(deposit!.amountCents)}) to ${payment.label}${v.partial ? ' as part of it' : ''}.`;
      } else {
        await this.api.invoke(unmatchPayment, { transactionId: a.match.transactionId, entityId: payment.entityId });
        notice = `Unmatched ${a.match.description || 'the deposit'} from ${payment.label}.`;
      }
      if (!this.isActive(payment.entityId)) return;
      this.paymentAction.set(null);
      this.notice.set(notice);
      this.bumpFigures();
      this.matchesVersion.update((v) => v + 1);
      if (this.paymentsId() === payment.contractId) void this.loadPayments(payment.entityId, payment.contractId, true);
    } catch (e) {
      if (!this.isActive(payment.entityId)) return;
      this.paymentsError.set(problemText(e, `Could not update ${payment.label}.`));
    } finally {
      this.saving.set(false);
    }
  }

  /** "1 active, 2 drafts", or "None". */
  protected contractCounts(c: ClientResponse): string {
    const parts = [];
    if (c.activeContracts) parts.push(`${c.activeContracts} active`);
    if (c.draftContracts) parts.push(`${c.draftContracts} draft${c.draftContracts === 1 ? '' : 's'}`);
    return parts.length ? parts.join(', ') : 'None open';
  }

  protected invalid(form: 'client' | 'contract', name: string): boolean {
    const control = form === 'client' ? this.clientForm.get(name) : this.contractForm.get(name);
    return !!control && control.invalid && control.touched;
  }
}
