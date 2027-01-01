import { TestBed } from '@angular/core/testing';
import { Api } from '../../api/api';
import { createClient } from '../../api/fn/clients/create-client';
import { draftContract } from '../../api/fn/clients/draft-contract';
import { endContract } from '../../api/fn/clients/end-contract';
import { listClientContracts } from '../../api/fn/clients/list-client-contracts';
import { listClients } from '../../api/fn/clients/list-clients';
import { listExpectedPayments } from '../../api/fn/clients/list-expected-payments';
import { listPaymentSuggestions } from '../../api/fn/clients/list-payment-suggestions';
import { listUnmatchedDeposits } from '../../api/fn/clients/list-unmatched-deposits';
import { matchExpectedPayment } from '../../api/fn/clients/match-expected-payment';
import { unmatchPayment } from '../../api/fn/clients/unmatch-payment';
import { setExpectedPaymentInvoice } from '../../api/fn/clients/set-expected-payment-invoice';
import { waiveExpectedPayment } from '../../api/fn/clients/waive-expected-payment';
import { renewContract } from '../../api/fn/clients/renew-contract';
import { signContract } from '../../api/fn/clients/sign-contract';
import { ClientResponse } from '../../api/models/client-response';
import { ContractResponse } from '../../api/models/contract-response';
import { DepositSuggestions } from '../../api/models/deposit-suggestions';
import { ExpectedPaymentResponse } from '../../api/models/expected-payment-response';
import { SessionStore } from '../../core/session.store';
import { deferred, Deferred, FakeApi, settle } from '../../testing/fake-api';
import {
  buildTerms,
  dayAfter,
  depositLabel,
  emptyTerms,
  historyLabel,
  parsePayerNames,
  paymentAmountLabel,
  paymentOpen,
  periodEstimate,
  problemText,
  receivedLabel,
  termLabel,
  termsLabel,
  termsToInput,
  yearAfter,
} from './worlds';
import { WorldsPage } from './worlds.page';

const BUSINESS = { id: 'b', kind: 'Business', name: 'Acme LLC', playerLabel: 'P1' };
const PERSONAL = { id: 'p', kind: 'Personal', name: 'Personal', playerLabel: 'P2' };

const RETAINER = { kind: 'Retainer' as const, amountCents: 250000, every: 'Monthly' as const, dueDay: 1 };

function client(entityId: string, id: string, name: string, over: Partial<ClientResponse> = {}): ClientResponse {
  return { id, entityId, name, payerNames: [], contactNotes: null, activeContracts: 0, draftContracts: 0, ...over };
}

function contract(entityId: string, clientId: string, id: string, title: string, over: Partial<ContractResponse> = {}): ContractResponse {
  return {
    id,
    entityId,
    clientId,
    title,
    startDate: '2027-01-01',
    endDate: '2027-12-31',
    status: 'Draft',
    signedOn: null,
    endedOn: null,
    endReason: null,
    terms: RETAINER,
    periodEstimateCents: 250000,
    rates: [{ from: '2027-01-01', terms: RETAINER }],
    history: [{ change: 'Drafted', on: '2027-01-01', at: '2026-12-31T12:00:00Z', terms: RETAINER, note: title }],
    ...over,
  };
}

function payment(id: string, label: string, over: Partial<ExpectedPaymentResponse> = {}): ExpectedPaymentResponse {
  return {
    id,
    entityId: 'b',
    clientId: 'c1',
    contractId: 'k1',
    kind: 'Retainer',
    label,
    periodStart: null,
    periodEnd: null,
    dueDate: '2027-01-01',
    amountCents: 250000,
    isEstimate: false,
    scheduledCents: 250000,
    invoiced: false,
    invoiceNumber: null,
    status: 'Expected',
    waivedAt: null,
    receivedCents: 0,
    remainingCents: 250000,
    receivedOn: null,
    matches: [],
    ...over,
  };
}

describe('expected payment helpers (#39)', () => {
  it('labels the amount, marking an estimate, and says which can still change', () => {
    expect(paymentAmountLabel(payment('e1', 'Retainer for January 2027'))).toBe('$2,500.00');
    expect(paymentAmountLabel(payment('e2', 'Hours', { isEstimate: true, amountCents: 300000 }))).toBe('est. $3,000.00');
    expect(paymentAmountLabel(payment('e3', 'Hours', { isEstimate: true, amountCents: 0 }))).toBe('Not estimated');
    expect(paymentOpen(payment('e1', 'x'))).toBe(true);
    expect(paymentOpen(payment('e1', 'x', { status: 'Overdue' }))).toBe(true);
    expect(paymentOpen(payment('e1', 'x', { status: 'Waived' }))).toBe(false);
    expect(paymentOpen(payment('e1', 'x', { status: 'Received' }))).toBe(false);
  });
});

describe('payment matching helpers (#40)', () => {
  it('labels a deposit and what a payment has received', () => {
    expect(depositLabel({ transactionId: 't', entityId: 'b', accountId: 'a', postedOn: '2027-03-02', amountCents: 250000, description: 'ACH SAMPLE' })).toBe(
      'Mar 2, 2027 · ACH SAMPLE · $2,500.00',
    );
    expect(receivedLabel(payment('e1', 'x'))).toBe('');
    expect(receivedLabel(payment('e1', 'x', { receivedCents: 100000, remainingCents: 150000 }))).toBe('Part received $1,000.00, $1,500.00 to go');
    expect(receivedLabel(payment('e1', 'x', { isEstimate: true, amountCents: 0, receivedCents: 100000, remainingCents: 0 }))).toBe('Part received $1,000.00');
    expect(receivedLabel(payment('e1', 'x', { status: 'Received', receivedCents: 250000, remainingCents: 0, receivedOn: '2027-03-02' }))).toBe(
      'Received $2,500.00 on Mar 2, 2027',
    );
  });
});

describe('worlds helpers (#38)', () => {
  it('labels each kind of terms in a line', () => {
    expect(termsLabel(RETAINER)).toBe('$2,500.00 monthly, due on day 1');
    expect(termsLabel({ kind: 'Retainer', amountCents: 90000, every: 'Quarterly', dueDay: 15 })).toBe('$900.00 quarterly, due on day 15');
    expect(termsLabel({ kind: 'Hourly', hourlyRateCents: 15000, cadence: 'BiWeekly' })).toBe('$150.00 an hour, invoiced every two weeks');
    expect(termsLabel({ kind: 'Hourly', hourlyRateCents: 15000, cadence: 'Monthly', expectedHours: 20 })).toBe(
      '$150.00 an hour, invoiced monthly, about 20 hours (est. $3,000.00)',
    );
    expect(
      termsLabel({
        kind: 'Milestone',
        milestones: [
          { name: 'Design', amountCents: 200000, dueDate: '2027-03-01' },
          { name: 'Launch', amountCents: 400000, dueDate: '2027-06-01' },
        ],
      }),
    ).toBe('2 milestones: Design $2,000.00 Mar 1, 2027; Launch $4,000.00 Jun 1, 2027');
    expect(periodEstimate({ kind: 'Hourly', hourlyRateCents: 12500, cadence: 'Monthly' })).toBeNull();
  });

  it('says what each change in the history did', () => {
    const at = '2027-01-01T00:00:00Z';
    expect(historyLabel({ change: 'Drafted', on: '2027-01-01', at, terms: RETAINER, note: 'Retainer' })).toBe(
      'Drafted "Retainer", starting Jan 1, 2027: $2,500.00 monthly, due on day 1',
    );
    expect(historyLabel({ change: 'Signed', on: '2026-12-20', at, terms: null, note: null })).toBe('Signed on Dec 20, 2026');
    expect(historyLabel({ change: 'RateChanged', on: '2027-07-01', at, terms: RETAINER, note: null })).toBe(
      'New terms from Jul 1, 2027: $2,500.00 monthly, due on day 1',
    );
    expect(historyLabel({ change: 'Renewed', on: '2028-12-31', at, terms: null, note: null })).toBe('Renewed to Dec 31, 2028');
    expect(historyLabel({ change: 'Ended', on: '2028-06-30', at, terms: null, note: 'Wrapped up' })).toBe('Ended on Jun 30, 2028: Wrapped up');
    expect(termLabel('2027-01-01', null)).toBe('from Jan 1, 2027');
    expect(termLabel('2027-01-01', '2027-12-31')).toBe('Jan 1, 2027 – Dec 31, 2027');
  });

  it('builds the terms to send from the form, with only the kind’s own fields', () => {
    expect(buildTerms({ ...emptyTerms(), amount: '2,500', dueDay: '15', rate: '99' })).toEqual({
      terms: { kind: 'Retainer', amountCents: 250000, every: 'Monthly', dueDay: 15 },
    });
    expect(buildTerms({ ...emptyTerms(), amount: '' })).toEqual({ error: 'Enter the retainer amount.' });
    expect(buildTerms({ ...emptyTerms(), amount: '10', dueDay: '32' })).toEqual({ error: 'Pick the day of the month it is due, 1 to 31.' });
    expect(buildTerms({ ...emptyTerms(), kind: 'Hourly', rate: '150.50', cadence: 'BiWeekly', expectedHours: '' })).toEqual({
      terms: { kind: 'Hourly', hourlyRateCents: 15050, cadence: 'BiWeekly', expectedHours: null },
    });
    expect(buildTerms({ ...emptyTerms(), kind: 'Hourly', rate: '150', expectedHours: '1.5' })).toEqual({
      error: 'Expected hours are a whole number, or leave them out.',
    });
    expect(buildTerms({ ...emptyTerms(), kind: 'Milestone' })).toEqual({ error: 'Add at least one milestone.' });
    expect(buildTerms({ ...emptyTerms(), kind: 'Milestone', milestones: [{ name: ' Design ', amount: '2000', dueDate: '2027-03-01' }] })).toEqual({
      terms: { kind: 'Milestone', milestones: [{ name: 'Design', amountCents: 200000, dueDate: '2027-03-01' }] },
    });
    expect(buildTerms({ ...emptyTerms(), kind: 'Milestone', milestones: [{ name: 'Design', amount: '', dueDate: '2027-03-01' }] })).toEqual({
      error: 'Fill in milestone 1: name, amount and due date.',
    });
  });

  it('starts a rate change from the terms in force', () => {
    expect(buildTerms(termsToInput(RETAINER))).toEqual({ terms: RETAINER });
    const hourly = { kind: 'Hourly' as const, hourlyRateCents: 12550, cadence: 'BiWeekly' as const, expectedHours: 10 };
    expect(buildTerms(termsToInput(hourly))).toEqual({ terms: hourly });
  });

  it('reads payer names one per line or comma-separated, and a year on', () => {
    expect(parsePayerNames(' SAMPLE CLIENT INC \n\nSMPL, other ')).toEqual(['SAMPLE CLIENT INC', 'SMPL', 'other']);
    expect(yearAfter('2027-12-31')).toBe('2028-12-31');
    expect(yearAfter('2028-02-29')).toBe('2029-02-28');
  });

  it('reads the API’s refusal, also when it comes as text', () => {
    expect(problemText({ error: { errors: { name: ['Name is required.'] } } }, 'x')).toBe('Name is required.');
    expect(problemText({ error: '{"title":"That client has contracts."}' }, 'x')).toBe('That client has contracts.');
    expect(problemText({ error: 'not json' }, 'Could not delete.')).toBe('Could not delete.');
    expect(problemText(null, 'Could not delete.')).toBe('Could not delete.');
  });
});

describe('WorldsPage', () => {
  let api: FakeApi;
  let clientLists: Map<string, Deferred<ClientResponse[]>[]>;
  let contractLists: Map<string, Deferred<ContractResponse[]>[]>;
  let session: SessionStore;

  beforeEach(async () => {
    localStorage.clear();
    clientLists = new Map();
    contractLists = new Map();
    api = new FakeApi()
      .on(listClients, (p) => {
        const d = deferred<ClientResponse[]>();
        clientLists.set(p.entityId, [...(clientLists.get(p.entityId) ?? []), d]);
        return d.promise;
      })
      .on(listClientContracts, (p) => {
        const d = deferred<ContractResponse[]>();
        contractLists.set(p.clientId, [...(contractLists.get(p.clientId) ?? []), d]);
        return d.promise;
      });
    await TestBed.configureTestingModule({
      imports: [WorldsPage],
      providers: [{ provide: Api, useValue: api }],
    }).compileComponents();
    session = TestBed.inject(SessionStore);
    session.me.set({ displayName: 'Owner', tenantId: 't', entities: [BUSINESS, PERSONAL] });
    session.selectPlayer(BUSINESS.id);
  });

  async function render() {
    const fixture = TestBed.createComponent(WorldsPage);
    fixture.detectChanges();
    await settle();
    return fixture;
  }

  async function update(fixture: { detectChanges(): void }) {
    await settle();
    fixture.detectChanges();
    await settle();
    fixture.detectChanges();
  }

  const texts = (el: HTMLElement, id: string) => Array.from(el.querySelectorAll(`[data-testid="${id}"]`)).map((t) => t.textContent?.trim());
  const button = (el: HTMLElement, name: string) =>
    Array.from(el.querySelectorAll('button')).find((b) => (b.getAttribute('aria-label') ?? b.textContent?.trim()) === name) as HTMLButtonElement;
  const input = (el: HTMLElement, label: string) =>
    Array.from(el.querySelectorAll('label')).find((l) => l.querySelector('span')?.textContent?.trim().startsWith(label))!.querySelector(
      'input, select, textarea',
    ) as HTMLInputElement;
  const type = (el: HTMLElement, label: string, value: string) => {
    const field = input(el, label);
    field.value = value;
    field.dispatchEvent(new Event(field.tagName === 'SELECT' ? 'change' : 'input'));
  };
  const latestClients = (entity: string) => clientLists.get(entity)!.at(-1)!;
  const latestContracts = (clientId: string) => contractLists.get(clientId)!.at(-1)!;

  async function openAcmeClient(fixture: Awaited<ReturnType<typeof render>>, contracts: ContractResponse[]) {
    const el = fixture.nativeElement as HTMLElement;
    latestClients('b').resolve([client('b', 'c1', 'Sample Client', { draftContracts: contracts.length })]);
    await update(fixture);
    button(el, 'Open Sample Client').click();
    await update(fixture);
    latestContracts('c1').resolve(contracts);
    await update(fixture);
    return el;
  }

  it('lists the player’s clients and keeps the newest player when an older answer comes late', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    const region = el.querySelector('section[aria-label="Clients"]')!;
    expect(region.getAttribute('aria-busy')).toBe('true');
    expect(api.calls[0].params).toEqual({ entityId: 'b' });

    session.selectPlayer(PERSONAL.id);
    await update(fixture);
    latestClients('p').resolve([client('p', 'c2', 'Sample Client Two', { payerNames: ['SAMPLE TWO'], activeContracts: 1, draftContracts: 2 })]);
    await settle();
    clientLists.get('b')![0].resolve([client('b', 'c1', 'Sample Client')]);
    await update(fixture);

    expect(texts(el, 'client-name')).toEqual(['Sample Client Two']);
    expect(texts(el, 'client-payers')).toEqual(['SAMPLE TWO']);
    expect(texts(el, 'client-contracts')).toEqual(['1 active, 2 drafts']);
    expect(region.getAttribute('aria-busy')).toBe('false');
  });

  it('opens a client’s contracts and clears them when the player changes', async () => {
    const fixture = await render();
    const el = await openAcmeClient(fixture, [
      contract('b', 'c1', 'k1', 'Monthly retainer', { status: 'Active', signedOn: '2026-12-20' }),
      contract('b', 'c1', 'k2', 'Website build', { endDate: null }),
    ]);
    // The open client also loads its progress and requirements (#41, #42): find the contracts call among them.
    expect(api.calls.filter((c) => c.fn === listClientContracts).at(-1)!.params).toEqual({ clientId: 'c1', entityId: 'b' });
    expect(texts(el, 'contract-title')).toEqual(['Monthly retainer', 'Website build']);
    expect(texts(el, 'contract-status')).toEqual(['Active', 'Draft']);
    expect(texts(el, 'contract-terms')).toEqual(['$2,500.00 monthly, due on day 1', '$2,500.00 monthly, due on day 1']);
    expect(texts(el, 'contract-term')).toEqual(['Jan 1, 2027 – Dec 31, 2027', 'from Jan 1, 2027']);
    // Renew only for an active contract with an end date; sign only for a draft.
    expect(button(el, 'Renew Monthly retainer')).toBeTruthy();
    expect(button(el, 'Sign Monthly retainer')).toBeUndefined();
    expect(button(el, 'Renew Website build')).toBeUndefined();
    expect(button(el, 'Sign Website build')).toBeTruthy();

    session.selectPlayer(PERSONAL.id);
    await update(fixture);
    expect(el.querySelector('[data-testid="client-detail"]')).toBeNull();
    expect(texts(el, 'client-name')).toEqual([]);
  });

  it('drops a late contract list for a client that was closed', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latestClients('b').resolve([client('b', 'c1', 'Sample Client'), client('b', 'c2', 'Sample Client Two')]);
    await update(fixture);
    button(el, 'Open Sample Client').click();
    await update(fixture);
    button(el, 'Open Sample Client Two').click();
    await update(fixture);
    latestContracts('c2').resolve([contract('b', 'c2', 'k2', 'Second')]);
    await settle();
    contractLists.get('c1')![0].resolve([contract('b', 'c1', 'k1', 'First')]);
    await update(fixture);
    expect(texts(el, 'contract-title')).toEqual(['Second']);
  });

  it('adds a client with payer names, then opens it', async () => {
    const created: unknown[] = [];
    api.on(createClient, (p) => {
      created.push(p);
      return client('b', 'c9', 'Sample Client', { payerNames: ['SAMPLE CLIENT INC'] });
    });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latestClients('b').resolve([]);
    await update(fixture);
    expect(el.textContent).toContain('No clients yet.');

    button(el, '+ NEW WORLD').click();
    fixture.detectChanges();
    type(el, 'Name', ' Sample Client ');
    type(el, 'Payer names', 'SAMPLE CLIENT INC\n');
    el.querySelector<HTMLFormElement>('form[aria-labelledby="client-form-h"]')!.dispatchEvent(new Event('submit'));
    await update(fixture);
    expect(created).toEqual([{ entityId: 'b', body: { name: 'Sample Client', payerNames: ['SAMPLE CLIENT INC'], contactNotes: null } }]);
    expect(el.querySelector('[data-testid="worlds-notice"]')?.textContent).toContain('Added Sample Client.');

    latestClients('b').resolve([client('b', 'c9', 'Sample Client', { payerNames: ['SAMPLE CLIENT INC'] })]);
    await update(fixture);
    expect(contractLists.get('c9')!.length).toBe(1);
  });

  it('keeps the new player’s clients when a save for the old player answers late', async () => {
    const saving = deferred<ClientResponse>();
    api.on(createClient, () => saving.promise);
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latestClients('b').resolve([]);
    await update(fixture);
    button(el, '+ NEW WORLD').click();
    fixture.detectChanges();
    type(el, 'Name', 'Sample Client');
    el.querySelector<HTMLFormElement>('form[aria-labelledby="client-form-h"]')!.dispatchEvent(new Event('submit'));
    await update(fixture);

    session.selectPlayer(PERSONAL.id);
    await update(fixture);
    latestClients('p').resolve([client('p', 'c2', 'Sample Client Two')]);
    await update(fixture);
    saving.resolve(client('b', 'c9', 'Sample Client'));
    await update(fixture);

    expect(texts(el, 'client-name')).toEqual(['Sample Client Two']);
    expect(clientLists.get('b')!.length).toBe(1);
    expect(contractLists.get('c9')).toBeUndefined();
    expect(el.querySelector('[data-testid="client-detail"]')).toBeNull();
    expect(el.querySelector('[data-testid="worlds-notice"]')?.textContent?.trim()).toBe('');

    // Back to the first player: its list loads afresh.
    session.selectPlayer(BUSINESS.id);
    await update(fixture);
    expect(clientLists.get('b')!.length).toBe(2);
    latestClients('b').resolve([client('b', 'c9', 'Sample Client')]);
    await update(fixture);
    expect(texts(el, 'client-name')).toEqual(['Sample Client']);
  });

  it('days after a day, across a month and a year', () => {
    expect(dayAfter('2027-12-31')).toBe('2028-01-01');
    expect(dayAfter('2028-02-28')).toBe('2028-02-29');
    expect(dayAfter('2027-04-30')).toBe('2027-05-01');
  });

  it('says ADD CLIENT with arcade mode off', async () => {
    session.arcadeMode.set(false);
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('h2')?.textContent).toBe('CLIENTS');
    expect(button(el, '+ ADD CLIENT')).toBeTruthy();
  });

  it('drafts a contract with a retainer', async () => {
    const drafts: unknown[] = [];
    api.on(draftContract, (p) => {
      drafts.push(p);
      return contract('b', 'c1', 'k1', 'Monthly retainer');
    });
    const fixture = await render();
    const el = await openAcmeClient(fixture, []);

    button(el, '+ DRAFT CONTRACT').click();
    fixture.detectChanges();
    const form = el.querySelector<HTMLFormElement>('form[aria-labelledby="contract-form-h"]')!;
    form.dispatchEvent(new Event('submit'));
    await update(fixture);
    expect(form.querySelector('[role="alert"]')?.textContent).toContain('Fill in the title');

    type(el, 'Title', 'Monthly retainer');
    type(el, 'Starts', '2027-01-01');
    type(el, 'Ends', '2027-12-31');
    type(el, 'Amount', '2500');
    type(el, 'Due day of the month', '5');
    form.dispatchEvent(new Event('submit'));
    await update(fixture);
    expect(drafts).toEqual([
      {
        clientId: 'c1',
        entityId: 'b',
        body: { title: 'Monthly retainer', startDate: '2027-01-01', endDate: '2027-12-31', terms: { kind: 'Retainer', amountCents: 250000, every: 'Monthly', dueDay: 5 } },
      },
    ]);
    expect(el.querySelector('[data-testid="worlds-notice"]')?.textContent).toContain('Drafted Monthly retainer.');
    expect(contractLists.get('c1')!.length).toBe(2);
  });

  it('asks before signing, and No calls it off', async () => {
    const signs: unknown[] = [];
    api.on(signContract, (p) => {
      signs.push(p);
      return contract('b', 'c1', 'k1', 'Monthly retainer', { status: 'Active' });
    });
    const fixture = await render();
    const el = await openAcmeClient(fixture, [contract('b', 'c1', 'k1', 'Monthly retainer')]);

    button(el, 'Sign Monthly retainer').click();
    fixture.detectChanges();
    expect(el.querySelector('form[aria-label="Sign Monthly retainer"]')).toBeTruthy();
    button(el, 'No').click();
    fixture.detectChanges();
    expect(el.querySelector('form[aria-label="Sign Monthly retainer"]')).toBeNull();
    expect(signs).toEqual([]);

    button(el, 'Sign Monthly retainer').click();
    fixture.detectChanges();
    type(el, 'Signed on', '2026-12-20');
    button(el, 'Yes, sign').click();
    await update(fixture);
    expect(signs).toEqual([{ id: 'k1', entityId: 'b', body: { signedOn: '2026-12-20' } }]);
    expect(el.querySelector('[data-testid="worlds-notice"]')?.textContent).toContain('Signed Monthly retainer.');
  });

  it('renews a year on by default, with new terms only when asked', async () => {
    const renewals: unknown[] = [];
    api.on(renewContract, (p) => {
      renewals.push(p);
      return contract('b', 'c1', 'k1', 'Monthly retainer', { status: 'Active' });
    });
    const fixture = await render();
    const el = await openAcmeClient(fixture, [contract('b', 'c1', 'k1', 'Monthly retainer', { status: 'Active', signedOn: '2027-01-01' })]);

    button(el, 'Renew Monthly retainer').click();
    fixture.detectChanges();
    expect(input(el, 'New end date').value).toBe('2028-12-31');
    expect(el.querySelector('co-terms-editor')).toBeNull();
    button(el, 'Yes, renew').click();
    await update(fixture);
    expect(renewals).toEqual([{ id: 'k1', entityId: 'b', body: { newEndDate: '2028-12-31', terms: null } }]);
  });

  it('labels new terms on a renewal from the day after the old end date, as the API applies them', async () => {
    const renewals: unknown[] = [];
    api.on(renewContract, (p) => {
      renewals.push(p);
      return contract('b', 'c1', 'k1', 'Monthly retainer', { status: 'Active' });
    });
    const fixture = await render();
    const el = await openAcmeClient(fixture, [contract('b', 'c1', 'k1', 'Monthly retainer', { status: 'Active', signedOn: '2027-01-01' })]);

    button(el, 'Renew Monthly retainer').click();
    fixture.detectChanges();
    const box = el.querySelector('input[formControlName="changeTerms"]') as HTMLInputElement;
    // The old end date is Dec 31, 2027: the new terms start on Jan 1, 2028, never on the old end date itself.
    expect(box.closest('label')!.textContent!.replace(/\s+/g, ' ').trim()).toBe('New terms from Jan 1, 2028');
    expect(el.textContent).not.toContain('New terms from Dec 31, 2027');
    box.click();
    fixture.detectChanges();
    expect(el.querySelector('co-terms-editor')).not.toBeNull();
    button(el, 'Yes, renew').click();
    await update(fixture);
    expect(renewals).toEqual([{ id: 'k1', entityId: 'b', body: { newEndDate: '2028-12-31', terms: RETAINER } }]);
  });

  it('needs a reason to end a contract, and shows the API’s refusal', async () => {
    const ends: unknown[] = [];
    api.on(endContract, (p) => {
      ends.push(p);
      throw { error: { title: 'That contract has already ended.' } };
    });
    const fixture = await render();
    const el = await openAcmeClient(fixture, [contract('b', 'c1', 'k1', 'Monthly retainer', { status: 'Active' })]);

    button(el, 'End Monthly retainer').click();
    fixture.detectChanges();
    button(el, 'Yes, end').click();
    await update(fixture);
    expect(ends).toEqual([]);
    expect(el.textContent).toContain('Say why it ended.');

    type(el, 'Reason', 'Wrapped up');
    button(el, 'Yes, end').click();
    await update(fixture);
    expect((ends[0] as { body: unknown }).body).toEqual({ endedOn: expect.any(String), reason: 'Wrapped up' });
    expect(el.textContent).toContain('That contract has already ended.');
  });

  it('shows a contract’s history as a timeline', async () => {
    const fixture = await render();
    const el = await openAcmeClient(fixture, [
      contract('b', 'c1', 'k1', 'Monthly retainer', {
        status: 'Ended',
        history: [
          { change: 'Drafted', on: '2027-01-01', at: '2026-12-01T00:00:00Z', terms: RETAINER, note: 'Monthly retainer' },
          { change: 'Signed', on: '2026-12-20', at: '2026-12-20T00:00:00Z', terms: null, note: null },
          { change: 'Ended', on: '2027-06-30', at: '2027-06-30T00:00:00Z', terms: null, note: 'Wrapped up' },
        ],
      }),
    ]);
    expect(button(el, 'End Monthly retainer')).toBeUndefined();
    expect(button(el, 'New terms for Monthly retainer')).toBeUndefined();

    button(el, 'History of Monthly retainer').click();
    fixture.detectChanges();
    expect(texts(el, 'history-item')).toEqual([
      'Drafted "Monthly retainer", starting Jan 1, 2027: $2,500.00 monthly, due on day 1',
      'Signed on Dec 20, 2026',
      'Ended on Jun 30, 2027: Wrapped up',
    ]);
    button(el, 'History of Monthly retainer').click();
    fixture.detectChanges();
    expect(texts(el, 'history-item')).toEqual([]);
  });

  describe('expected payments (#39)', () => {
    let paymentLists: Deferred<ExpectedPaymentResponse[]>[];

    beforeEach(() => {
      paymentLists = [];
      api.on(listExpectedPayments, () => {
        const d = deferred<ExpectedPaymentResponse[]>();
        paymentLists.push(d);
        return d.promise;
      });
    });

    const active = () => contract('b', 'c1', 'k1', 'Monthly retainer', { status: 'Active', signedOn: '2027-01-01' });

    it('shows a contract’s expected payments with status pills, only for a signed one', async () => {
      const fixture = await render();
      const el = await openAcmeClient(fixture, [
        active(),
        contract('b', 'c1', 'k2', 'Website build'),
        contract('b', 'c1', 'k3', 'Never signed', { status: 'Ended', endedOn: '2027-06-30', endReason: 'Dropped' }),
      ]);
      expect(button(el, 'Expected payments of Website build')).toBeUndefined();
      expect(button(el, 'Expected payments of Never signed')).toBeUndefined();

      button(el, 'Expected payments of Monthly retainer').click();
      await update(fixture);
      const region = el.querySelector('section[aria-label="Expected payments of Monthly retainer"]')!;
      expect(region.getAttribute('aria-busy')).toBe('true');
      expect(api.calls.at(-1)!.params).toEqual({ entityId: 'b', contractId: 'k1', status: undefined });
      paymentLists[0].resolve([
        payment('e1', 'Retainer for January 2027', { status: 'Overdue' }),
        payment('e2', 'Hours Feb 1 – Feb 28, 2027', { kind: 'Hourly', isEstimate: true, amountCents: 300000, dueDate: '2027-02-28' }),
        payment('e3', 'Retainer for March 2027', { status: 'Waived', dueDate: '2027-03-01', invoiceNumber: 'INV-7' }),
      ]);
      await update(fixture);
      expect(region.getAttribute('aria-busy')).toBe('false');
      expect(texts(el, 'payment-due')).toEqual(['Jan 1, 2027', 'Feb 28, 2027', 'Mar 1, 2027']);
      expect(texts(el, 'payment-amount')).toEqual(['$2,500.00', 'est. $3,000.00', '$2,500.00']);
      expect(texts(el, 'payment-status')).toEqual(['Overdue', 'Expected', 'Waived']);
      expect(el.querySelector('[data-testid="payment-status"]')!.className).toContain('pill-crit');
      expect(texts(el, 'payment-invoice')).toEqual(['Invoice INV-7']);
      expect(button(el, 'Waive Retainer for March 2027')).toBeUndefined();
      expect(button(el, 'Waive Retainer for January 2027')).toBeTruthy();

      button(el, 'Expected payments of Monthly retainer').click();
      fixture.detectChanges();
      expect(el.querySelector('section[aria-label="Expected payments of Monthly retainer"]')).toBeNull();
    });

    it('filters by status and drops an older answer that comes late', async () => {
      const fixture = await render();
      const el = await openAcmeClient(fixture, [active()]);
      button(el, 'Expected payments of Monthly retainer').click();
      await update(fixture);
      type(el, 'Status', 'Overdue');
      await update(fixture);
      expect(api.calls.at(-1)!.params).toEqual({ entityId: 'b', contractId: 'k1', status: 'Overdue' });
      paymentLists[1].resolve([payment('e1', 'Retainer for January 2027', { status: 'Overdue' })]);
      await settle();
      paymentLists[0].resolve([payment('e1', 'Retainer for January 2027', { status: 'Overdue' }), payment('e2', 'Retainer for February 2027')]);
      await update(fixture);
      expect(texts(el, 'payment-label')).toEqual(['Retainer for January 2027']);
    });

    it('sets the invoiced amount after asking, and waives only on yes', async () => {
      const invoices: unknown[] = [];
      const waivers: unknown[] = [];
      api
        .on(setExpectedPaymentInvoice, (p) => {
          invoices.push(p);
          return payment('e2', 'Hours', { amountCents: 287500, invoiced: true });
        })
        .on(waiveExpectedPayment, (p) => {
          waivers.push(p);
          return payment('e1', 'Retainer for January 2027', { status: 'Waived' });
        });
      const fixture = await render();
      const el = await openAcmeClient(fixture, [active()]);
      button(el, 'Expected payments of Monthly retainer').click();
      await update(fixture);
      paymentLists[0].resolve([
        payment('e1', 'Retainer for January 2027', { status: 'Overdue' }),
        payment('e2', 'Hours', { kind: 'Hourly', isEstimate: true, amountCents: 0 }),
      ]);
      await update(fixture);

      button(el, 'Set invoiced amount for Hours').click();
      fixture.detectChanges();
      expect(el.querySelector('form[aria-label="Invoiced amount for Hours"]')).toBeTruthy();
      button(el, 'Yes, save').click();
      await update(fixture);
      expect(invoices).toEqual([]);
      expect(el.textContent).toContain('Enter the invoiced amount.');
      type(el, 'Invoiced ($)', '2,875');
      type(el, 'Invoice number', ' INV-0001 ');
      button(el, 'Yes, save').click();
      await update(fixture);
      expect(invoices).toEqual([{ id: 'e2', entityId: 'b', body: { amountCents: 287500, invoiceNumber: 'INV-0001' } }]);
      expect(el.querySelector('[data-testid="worlds-notice"]')?.textContent).toContain('Saved the invoiced amount for Hours.');
      expect(paymentLists.length).toBe(2);

      button(el, 'Waive Retainer for January 2027').click();
      fixture.detectChanges();
      button(el, 'No').click();
      fixture.detectChanges();
      expect(waivers).toEqual([]);
      button(el, 'Waive Retainer for January 2027').click();
      fixture.detectChanges();
      button(el, 'Yes, waive').click();
      await update(fixture);
      expect(waivers).toEqual([{ id: 'e1', entityId: 'b' }]);
      expect(el.querySelector('[data-testid="worlds-notice"]')?.textContent).toContain('Waived Retainer for January 2027.');
    });

    it('matches a chosen deposit by hand, in part, and unmatches after asking (#40)', async () => {
      const matches: unknown[] = [];
      const unmatches: unknown[] = [];
      api
        .on(listUnmatchedDeposits, () => [
          { transactionId: 't1', entityId: 'b', accountId: 'a', postedOn: '2027-01-03', amountCents: 100000, description: 'ACH SAMPLE CLIENT' },
        ])
        .on(matchExpectedPayment, (p) => {
          matches.push(p);
          return payment('e1', 'Retainer for January 2027');
        })
        .on(unmatchPayment, (p) => {
          unmatches.push(p);
          return payment('e2', 'Retainer for February 2027');
        });
      const fixture = await render();
      const el = await openAcmeClient(fixture, [active()]);
      button(el, 'Expected payments of Monthly retainer').click();
      await update(fixture);
      paymentLists[0].resolve([
        payment('e1', 'Retainer for January 2027', { status: 'Overdue' }),
        payment('e2', 'Retainer for February 2027', {
          status: 'Received',
          receivedCents: 250000,
          remainingCents: 0,
          receivedOn: '2027-02-02',
          matches: [{ transactionId: 't0', amountCents: 250000, receivedOn: '2027-02-02', description: 'WIRE SAMPLE', partial: false }],
        }),
      ]);
      await update(fixture);
      expect(texts(el, 'payment-received')).toEqual(['Received $2,500.00 on Feb 2, 2027']);
      expect(texts(el, 'payment-match')).toEqual(['Paid: WIRE SAMPLE, $2,500.00 on Feb 2, 2027']);
      expect(button(el, 'Match a deposit to Retainer for February 2027')).toBeUndefined();

      button(el, 'Match a deposit to Retainer for January 2027').click();
      await update(fixture);
      const form = el.querySelector('form[aria-label="Match a deposit to Retainer for January 2027"]') as HTMLElement;
      expect(Array.from(form.querySelectorAll('option')).map((o) => o.textContent?.trim())).toEqual([
        'Pick a deposit',
        'Jan 3, 2027 · ACH SAMPLE CLIENT · $1,000.00',
      ]);
      button(el, 'Yes, match').click();
      await update(fixture);
      expect(matches).toEqual([]);
      expect(el.textContent).toContain('Pick the deposit that paid it.');
      type(form, 'Deposit', 't1');
      (form.querySelector('input[type="checkbox"]') as HTMLInputElement).click();
      button(el, 'Yes, match').click();
      await update(fixture);
      expect(matches).toEqual([{ id: 'e1', entityId: 'b', body: { transactionId: 't1', partial: true } }]);
      expect(el.querySelector('[data-testid="worlds-notice"]')?.textContent).toContain(
        'Matched ACH SAMPLE CLIENT ($1,000.00) to Retainer for January 2027 as part of it.',
      );

      button(el, 'Unmatch WIRE SAMPLE from Retainer for February 2027').click();
      fixture.detectChanges();
      button(el, 'No').click();
      fixture.detectChanges();
      expect(unmatches).toEqual([]);
      button(el, 'Unmatch WIRE SAMPLE from Retainer for February 2027').click();
      fixture.detectChanges();
      button(el, 'Yes, unmatch').click();
      await update(fixture);
      expect(unmatches).toEqual([{ transactionId: 't0', entityId: 'b' }]);
      expect(el.querySelector('[data-testid="worlds-notice"]')?.textContent).toContain('Unmatched WIRE SAMPLE from Retainer for February 2027.');
    });
    it('reloads the open match payments view after a match or unmatch by hand, so a matched deposit is not suggested (#40)', async () => {
      const suggestionLists: Deferred<DepositSuggestions[]>[] = [];
      const t1 = { transactionId: 't1', entityId: 'b', accountId: 'a', postedOn: '2027-01-03', amountCents: 250000, description: 'ACH SAMPLE CLIENT' };
      api
        .on(listPaymentSuggestions, () => {
          const d = deferred<DepositSuggestions[]>();
          suggestionLists.push(d);
          return d.promise;
        })
        .on(listUnmatchedDeposits, () => [t1])
        .on(matchExpectedPayment, () => payment('e1', 'Retainer for January 2027', { status: 'Received' }))
        .on(unmatchPayment, () => payment('e1', 'Retainer for January 2027'));
      const fixture = await render();
      const el = await openAcmeClient(fixture, [active()]);
      button(el, 'MATCH PAYMENTS').click();
      await update(fixture);
      suggestionLists[0].resolve([{ deposit: t1, suggestions: [{
        payment: payment('e1', 'Retainer for January 2027', { status: 'Overdue' }), clientName: 'Sample Client', contractTitle: 'Monthly retainer',
        score: 85, reasons: ['Exact amount'], closeToEstimate: false, daysFromDue: 2, canBePartial: false,
      }] }]);
      await update(fixture);
      const matchView = () => el.querySelector('section[aria-label="Match payments"]') as HTMLElement;
      expect(texts(matchView(), 'suggestion-deposit')).toEqual(['ACH SAMPLE CLIENT']);

      button(el, 'Expected payments of Monthly retainer').click();
      await update(fixture);
      paymentLists[0].resolve([payment('e1', 'Retainer for January 2027', { status: 'Overdue' })]);
      await update(fixture);
      button(el, 'Match a deposit to Retainer for January 2027').click();
      await update(fixture);
      const form = el.querySelector('form[aria-label="Match a deposit to Retainer for January 2027"]') as HTMLElement;
      type(form, 'Deposit', 't1');
      button(el, 'Yes, match').click();
      await update(fixture);

      // Matched by hand: the view asks again, and the deposit's suggestion goes.
      expect(suggestionLists.length).toBe(2);
      suggestionLists[1].resolve([]);
      await update(fixture);
      expect(texts(matchView(), 'suggestion-deposit')).toEqual([]);

      // Unmatched by hand: the view asks again too.
      paymentLists.at(-1)!.resolve([
        payment('e1', 'Retainer for January 2027', {
          status: 'Received', receivedCents: 250000, remainingCents: 0, receivedOn: '2027-01-03',
          matches: [{ transactionId: 't1', amountCents: 250000, receivedOn: '2027-01-03', description: 'ACH SAMPLE CLIENT', partial: false }],
        }),
      ]);
      await update(fixture);
      button(el, 'Unmatch ACH SAMPLE CLIENT from Retainer for January 2027').click();
      fixture.detectChanges();
      button(el, 'Yes, unmatch').click();
      await update(fixture);
      expect(suggestionLists.length).toBe(3);
      expect(api.calls.filter((c) => c.fn === listPaymentSuggestions).every((c) => c.params.entityId === 'b')).toBe(true);
    });
  });
});
