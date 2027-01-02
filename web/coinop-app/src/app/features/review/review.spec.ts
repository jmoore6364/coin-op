import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { Api } from '../../api/api';
import { listClients } from '../../api/fn/clients/list-clients';
import { confirmReviewItem } from '../../api/fn/documents/confirm-review-item';
import { listReviewItems } from '../../api/fn/documents/list-review-items';
import { rejectReviewItem } from '../../api/fn/documents/reject-review-item';
import { ClientResponse } from '../../api/models/client-response';
import { ConfirmReviewRequest } from '../../api/models/confirm-review-request';
import { ReviewItemResponse } from '../../api/models/review-item-response';
import { SessionStore } from '../../core/session.store';
import { deferred, FakeApi, settle } from '../../testing/fake-api';
import { emptyTerms } from '../worlds/worlds';
import {
  buildConfirm,
  clientChoice,
  confirmedMessage,
  documentDateFor,
  expiryFor,
  kindHint,
  NEW_CLIENT,
  prefill,
  reviewCountLabel,
  ReviewInput,
  termsFromFields,
  titleFor,
} from './review';
import { ReviewPage } from './review.page';

const BUSINESS = { id: 'b', kind: 'Business' as const, name: 'Acme LLC', playerLabel: 'P1' };
const PERSONAL = { id: 'p', kind: 'Personal' as const, name: 'Personal', playerLabel: 'P2' };

const field = (name: string, value: string, confidence = 0.9) => ({ name, value, confidence });

function contractItem(extra: Partial<ReviewItemResponse> = {}): ReviewItemResponse {
  return {
    documentId: 'd1',
    entityId: 'b',
    title: 'scan one',
    type: 'Other',
    fileName: 'sample-contract.pdf',
    contentType: 'application/pdf',
    fileUrl: '/api/documents/vault/d1/file',
    expiresOn: null,
    readAt: '2027-01-02T10:00:00Z',
    kind: 'Contract',
    kindConfidence: 0.92,
    fields: [
      field('clientName', 'Sample Client'),
      field('title', 'Sample retainer'),
      field('startDate', '2027-03-01'),
      field('endDate', '2028-02-29'),
      field('billingKind', 'Retainer'),
      field('amountCents', '250000', 0.6),
      field('retainerEvery', 'Monthly'),
      field('dueDay', '5'),
    ],
    deadlines: [
      { id: 's1', title: 'Renewal notice: Sample retainer', dueOn: '2028-01-30', reason: 'Notice is due 30 days before the end.', kind: 'Renewal' },
      { id: 's2', title: 'Contract ends: Sample retainer', dueOn: '2028-02-29', reason: "The contract's end date.", kind: 'Renewal' },
    ],
    deadlinesExpected: 2,
    note: null,
    ...extra,
  };
}

const client = (id: string, name: string): ClientResponse => ({ id, name, entityId: 'b', activeContracts: 0, draftContracts: 0, contactNotes: null, payerNames: [] });

describe('review queue helpers (#50)', () => {
  it('prefills a contract from what was read, every suggested deadline kept', () => {
    const v = prefill(contractItem(), [client('c1', 'sample client ')]);
    expect(v.kind).toBe('Contract');
    expect(v.title).toBe('Sample retainer');
    expect(v.documentDate).toBe('2027-03-01');
    expect(v.deadlines.map((d) => [d.id, d.keep])).toEqual([
      ['s1', true],
      ['s2', true],
    ]);
    expect(v.contract).toMatchObject({ clientId: 'c1', clientName: 'Sample Client', startDate: '2027-03-01', endDate: '2028-02-29' });
    expect(v.contract.terms).toMatchObject({ kind: 'Retainer', amount: '2500.00', every: 'Monthly', dueDay: '5' });
  });

  it('picks the client by name, or a new one', () => {
    const clients = [client('c1', 'Sample Client'), client('c2', 'Other Client')];
    expect(clientChoice(clients, '  SAMPLE client')).toBe('c1');
    expect(clientChoice(clients, 'Someone Else')).toBe(NEW_CLIENT);
    expect(clientChoice(clients, '')).toBe(NEW_CLIENT);
  });

  it('fills the title, date and expiry as each kind reads them', () => {
    const f = [
      field('businessName', 'Acme LLC'),
      field('signedDate', '2027-01-15'),
      field('insurer', 'Sample Insurance Co'),
      field('effectiveDate', '2027-02-01'),
      field('expiryDate', '2028-02-01'),
      field('issuer', 'Sample Vendor'),
      field('invoiceNumber', 'INV-A'),
      field('merchant', 'Sample Cafe'),
      field('date', 'not a date'),
    ];
    expect(titleFor('W9', f, 'x')).toBe('W-9 Acme LLC');
    expect(titleFor('CertificateOfInsurance', f, 'x')).toBe('Certificate of insurance Sample Insurance Co');
    expect(titleFor('Invoice', f, 'x')).toBe('Invoice Sample Vendor INV-A');
    expect(titleFor('Receipt', f, 'x')).toBe('Receipt Sample Cafe');
    expect(titleFor('BankStatement', f, 'x')).toBe('Statement Sample Vendor');
    const statement = [field('issuer', 'Sample Bank'), field('periodStart', '2026-12-01'), field('periodEnd', '2026-12-31')];
    expect(titleFor('BankStatement', statement, 'x')).toBe('Statement Sample Bank December 2026');
    expect(titleFor('BankStatement', [], 'Sample Bank statement')).toBe('Sample Bank statement');
    expect(documentDateFor('BankStatement', statement)).toBe('2026-12-31');
    expect(documentDateFor('W9', f)).toBe('2027-01-15');
    expect(documentDateFor('Receipt', f)).toBe('');
    expect(documentDateFor('BankStatement', f)).toBe('');
    expect(expiryFor('CertificateOfInsurance', f, null)).toBe('2028-02-01');
    expect(expiryFor('W9', f, '2030-01-01')).toBe('2030-01-01');
    expect(expiryFor('Invoice', f, null)).toBe('');
  });

  it('reads hourly terms, and starts milestones with a row to fill in', () => {
    expect(termsFromFields([field('billingKind', 'Hourly'), field('hourlyRateCents', '15000'), field('invoiceCadence', 'BiWeekly')])).toMatchObject({
      kind: 'Hourly',
      rate: '150.00',
      cadence: 'BiWeekly',
    });
    expect(termsFromFields([field('billingKind', 'Milestone')]).milestones).toHaveLength(1);
    expect(termsFromFields([])).toEqual(emptyTerms());
  });

  it('sends only the deadlines kept, and a contract only for a contract', () => {
    const v = prefill(contractItem(), []);
    v.deadlines[1].keep = false;
    v.deadlines[0].title = '  Renewal notice: edited ';
    const built = buildConfirm(v, []) as { body: ConfirmReviewRequest };
    expect(built.body.deadlines).toEqual([{ suggestionId: 's1', title: 'Renewal notice: edited', dueOn: '2028-01-30' }]);
    expect(built.body.contract).toEqual({
      clientId: null,
      clientName: 'Sample Client',
      title: 'Sample retainer',
      startDate: '2027-03-01',
      endDate: '2028-02-29',
      billing: { kind: 'Retainer', amountCents: 250000, every: 'Monthly', dueDay: 5, hourlyRateCents: null, cadence: null, expectedHours: null, milestones: null },
    });

    const filed = buildConfirm({ ...v, kind: 'Receipt' }, []) as { body: ConfirmReviewRequest };
    expect(filed.body.contract).toBeNull();
    expect(filed.body.kind).toBe('Receipt');
  });

  it('sends a picked client by id and name', () => {
    const v = prefill(contractItem(), [client('c1', 'Sample Client')]);
    const built = buildConfirm(v, [client('c1', 'Sample Client')]) as { body: ConfirmReviewRequest };
    expect(built.body.contract).toMatchObject({ clientId: 'c1', clientName: 'Sample Client' });
  });

  it('says what is missing before anything is sent', () => {
    const v = (): ReviewInput => prefill(contractItem(), []);
    const error = (x: ReviewInput) => (buildConfirm(x, []) as { error: string }).error;
    expect(error({ ...v(), title: ' ' })).toBe('Give the document a title.');
    expect(error({ ...v(), kind: 'GovernmentId' })).toBe('Pick what kind of document it is.');
    const noDate = v();
    noDate.deadlines[0].dueOn = '';
    expect(error(noDate)).toBe('Give every deadline you keep a date.');
    const skipped = v();
    skipped.deadlines[0].dueOn = '';
    skipped.deadlines[0].keep = false;
    expect('body' in buildConfirm(skipped, [])).toBe(true);
    expect(error({ ...v(), contract: { ...v().contract, clientName: '' } })).toBe('Pick the client or name a new one.');
    expect(error({ ...v(), contract: { ...v().contract, startDate: '' } })).toBe('Pick the day the contract starts.');
    expect(error({ ...v(), contract: { ...v().contract, endDate: '2027-01-01' } })).toBe('The end date is on or after the start date.');
    expect(error({ ...v(), contract: { ...v().contract, terms: { ...emptyTerms(), amount: '' } } })).toBe('Enter the retainer amount.');
  });

  it('words what was done, with no advice', () => {
    expect(confirmedMessage('Sample retainer', 1, true, true)).toBe('Filed Sample retainer: 1 deadline added to Levels, draft contract started in Worlds.');
    expect(confirmedMessage('Receipt', 0, false, false)).toBe('Filed Receipt.');
    expect(confirmedMessage('W-9', 2, false, false)).toBe('Filed W-9: 2 deadlines added to Deadlines.');
    expect(kindHint('Contract', true)).toContain('draft contract in Worlds');
    expect(kindHint('Receipt', false)).toContain('Receipts');
    expect(kindHint('BankStatement', true)).toContain('Coins');
    expect(kindHint('W9', true)).toBeNull();
    expect(reviewCountLabel(1)).toBe('1 document to review');
    expect(reviewCountLabel(3)).toBe('3 documents to review');
  });
});

describe('ReviewPage (#50)', () => {
  let api: FakeApi;
  let items: ReviewItemResponse[];

  beforeEach(async () => {
    localStorage.clear();
    items = [contractItem(), contractItem({ documentId: 'd2', title: 'scan two', kind: 'Receipt', fields: [field('merchant', 'Sample Cafe')], deadlines: [], deadlinesExpected: 0 })];
    api = new FakeApi()
      .on(listReviewItems, () => items)
      .on(listClients, () => [client('c1', 'Sample Client')])
      .on(confirmReviewItem, (p) => ({ document: { title: p.body.title }, deadlinesSent: p.body.deadlines.length, contractDrafted: p.body.contract !== null }))
      .on(rejectReviewItem, () => ({}));
    await TestBed.configureTestingModule({
      imports: [ReviewPage],
      providers: [{ provide: Api, useValue: api }, provideRouter([])],
    }).compileComponents();
    const session = TestBed.inject(SessionStore);
    session.me.set({ displayName: 'Owner', tenantId: 't', entities: [BUSINESS, PERSONAL] });
    session.selectPlayer(BUSINESS.id);
  });

  async function render() {
    const fixture = TestBed.createComponent(ReviewPage);
    fixture.detectChanges();
    await settle();
    fixture.detectChanges();
    return { fixture, el: fixture.nativeElement as HTMLElement };
  }

  const button = (el: ParentNode, label: string) =>
    [...el.querySelectorAll<HTMLButtonElement>('button')].find((b) => b.getAttribute('aria-label') === label || b.textContent?.trim() === label)!;

  it('lists each document with its kind, the fields read with confidence, and the suggested deadlines', async () => {
    const { fixture, el } = await render();
    expect(el.querySelector('h2')?.textContent).toBe('LOOT');
    expect(el.querySelector('[data-testid="review-count"]')?.textContent?.trim()).toBe('2');
    const card = el.querySelector('article[aria-label="Review scan one"]')!;
    expect(card.querySelector('[data-testid="review-kind"]')?.textContent?.trim()).toBe('Looks like: Contract');
    expect(card.textContent).toContain('92% sure');
    expect([...card.querySelectorAll('[data-testid="review-field-value"]')].map((e) => e.textContent?.trim())).toContain('$2,500.00');
    expect(card.textContent).toContain('60% sure');
    expect(card.querySelectorAll('[data-testid="review-suggestion"]')).toHaveLength(2);
    expect(api.calls.find((c) => c.fn === listReviewItems)?.params).toEqual({ entityId: 'b' });
    fixture.destroy();
  });

  it('confirms a contract with one deadline unchecked, under the client picked by name', async () => {
    const { fixture, el } = await render();
    button(el, 'Review scan one').click();
    fixture.detectChanges();
    const form = el.querySelector('form[aria-label="Confirm scan one"]')!;
    expect(form.querySelectorAll('[data-testid="review-deadline"]')).toHaveLength(2);
    expect((form.querySelector('select[formcontrolname="clientId"]') as HTMLSelectElement).value).toBe('c1');
    expect(form.querySelector('[data-testid="review-hint"]')?.textContent).toContain('draft contract in Worlds');

    const uncheck = form.querySelector<HTMLInputElement>('input[aria-label="Add Contract ends: Sample retainer"]')!;
    uncheck.click();
    fixture.detectChanges();
    (form.querySelector('button[type="submit"]') as HTMLButtonElement).click();
    await settle();
    fixture.detectChanges();

    const sent = api.calls.find((c) => c.fn === confirmReviewItem)!.params;
    expect(sent.id).toBe('d1');
    expect(sent.entityId).toBe('b');
    expect(sent.body.deadlines.map((d: { suggestionId: string }) => d.suggestionId)).toEqual(['s1']);
    expect(sent.body.contract).toMatchObject({ clientId: 'c1', clientName: 'Sample Client', title: 'Sample retainer' });
    expect(el.querySelector('[data-testid="review-done"]')?.textContent?.trim()).toBe(
      'Filed Sample retainer: 1 deadline added to Levels, draft contract started in Worlds.',
    );
    expect(el.querySelector('article[aria-label="Review scan one"]')).toBeNull();
    expect(el.querySelector('[data-testid="review-count"]')?.textContent?.trim()).toBe('1');
    fixture.destroy();
  });

  it('changes the kind: the title follows and no contract is drafted', async () => {
    const { fixture, el } = await render();
    button(el, 'Review scan two').click();
    fixture.detectChanges();
    const form = el.querySelector('form[aria-label="Confirm scan two"]')!;
    expect((form.querySelector('input[formcontrolname="title"]') as HTMLInputElement).value).toBe('Receipt Sample Cafe');
    const kind = form.querySelector('select[formcontrolname="kind"]') as HTMLSelectElement;
    kind.value = 'Other';
    kind.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    expect((form.querySelector('input[formcontrolname="title"]') as HTMLInputElement).value).toBe('scan two');
    kind.value = 'Contract';
    kind.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    expect(form.querySelector('legend')?.parentElement).toBeTruthy();
    expect(form.textContent).toContain('Draft contract');
    kind.value = 'Invoice';
    kind.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    expect(form.textContent).not.toContain('Draft contract');

    (form.querySelector('button[type="submit"]') as HTMLButtonElement).click();
    await settle();
    fixture.detectChanges();
    const sent = api.calls.find((c) => c.fn === confirmReviewItem)!.params;
    expect(sent.body).toMatchObject({ kind: 'Invoice', contract: null, deadlines: [] });
    expect(el.querySelector('[data-testid="review-done"]')?.textContent?.trim()).toBe('Filed scan two.');
    fixture.destroy();
  });

  it('shows what is missing without calling the API', async () => {
    const { fixture, el } = await render();
    button(el, 'Review scan one').click();
    fixture.detectChanges();
    const form = el.querySelector('form[aria-label="Confirm scan one"]')!;
    const title = form.querySelector('input[formcontrolname="title"]') as HTMLInputElement;
    title.value = '';
    title.dispatchEvent(new Event('input'));
    (form.querySelector('button[type="submit"]') as HTMLButtonElement).click();
    await settle();
    fixture.detectChanges();
    expect(form.querySelector('[role="alert"]')?.textContent?.trim()).toBe('Give the document a title.');
    expect(api.calls.some((c) => c.fn === confirmReviewItem)).toBe(false);
    fixture.destroy();
  });

  it("shows the API's reason when it refuses", async () => {
    api.on(confirmReviewItem, () => Promise.reject({ error: { title: 'It was already reviewed.' } }));
    const { fixture, el } = await render();
    button(el, 'Review scan two').click();
    fixture.detectChanges();
    (el.querySelector('form[aria-label="Confirm scan two"] button[type="submit"]') as HTMLButtonElement).click();
    await settle();
    fixture.detectChanges();
    expect(el.querySelector('form[aria-label="Confirm scan two"] [role="alert"]')?.textContent?.trim()).toBe('It was already reviewed.');
    expect(el.querySelector('article[aria-label="Review scan two"]')).not.toBeNull();
    fixture.destroy();
  });

  it('rejects only after asking, and files nothing', async () => {
    const { fixture, el } = await render();
    button(el, 'Reject scan two').click();
    fixture.detectChanges();
    expect(api.calls.some((c) => c.fn === rejectReviewItem)).toBe(false);
    button(el, 'Yes, reject').click();
    await settle();
    fixture.detectChanges();
    expect(api.calls.find((c) => c.fn === rejectReviewItem)?.params).toEqual({ id: 'd2', entityId: 'b' });
    expect(el.querySelector('[data-testid="review-done"]')?.textContent?.trim()).toBe('Rejected what was read from scan two. Nothing was filed.');
    expect(el.querySelector('article[aria-label="Review scan two"]')).toBeNull();
    fixture.destroy();
  });

  it('says so when there is nothing to review, in plain words too', async () => {
    items = [];
    TestBed.inject(SessionStore).arcadeMode.set(false);
    const { fixture, el } = await render();
    expect(el.querySelector('h2')?.textContent).toBe('TO REVIEW');
    expect(el.querySelector('[data-testid="review-empty"]')?.textContent).toContain('Documents');
    fixture.destroy();
  });

  it("ignores a list that comes back after the player changed", async () => {
    const late = deferred<ReviewItemResponse[]>();
    api.on(listReviewItems, (p) => (p.entityId === 'b' ? late.promise : []));
    const { fixture, el } = await render();
    TestBed.inject(SessionStore).selectPlayer(PERSONAL.id);
    fixture.detectChanges();
    await settle();
    late.resolve([contractItem()]);
    await settle();
    fixture.detectChanges();
    expect(el.querySelectorAll('[data-testid="review-item"]')).toHaveLength(0);
    fixture.destroy();
  });
});
