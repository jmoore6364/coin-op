import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Api } from '../../api/api';
import { listPaymentSuggestions } from '../../api/fn/clients/list-payment-suggestions';
import { matchExpectedPayment } from '../../api/fn/clients/match-expected-payment';
import { rejectPaymentSuggestion } from '../../api/fn/clients/reject-payment-suggestion';
import { DepositSuggestions } from '../../api/models/deposit-suggestions';
import { ExpectedPaymentResponse } from '../../api/models/expected-payment-response';
import { PaymentSuggestion } from '../../api/models/payment-suggestion';
import { deferred, Deferred, FakeApi, settle } from '../../testing/fake-api';
import { MatchPayments } from './match-payments';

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
    dueDate: '2027-03-01',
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

function suggestion(p: ExpectedPaymentResponse, over: Partial<PaymentSuggestion> = {}): PaymentSuggestion {
  return {
    payment: p,
    clientName: 'Sample Client',
    contractTitle: 'Monthly retainer',
    score: 85,
    reasons: ['Exact amount', 'Payer name "SAMPLE CLIENT" in the description', '1 day after the due date'],
    closeToEstimate: false,
    daysFromDue: 1,
    canBePartial: false,
    ...over,
  };
}

function deposit(id: string, description: string, cents: number, suggestions: PaymentSuggestion[]): DepositSuggestions {
  return { deposit: { transactionId: id, entityId: 'b', accountId: 'a', postedOn: '2027-03-02', amountCents: cents, description }, suggestions };
}

@Component({
  imports: [MatchPayments],
  template: `<co-match-payments [entityId]="entity()" (matched)="matched = matched + 1" />`,
})
class Host {
  readonly entity = signal('b');
  matched = 0;
}

describe('MatchPayments (#40)', () => {
  let api: FakeApi;
  let lists: Map<string, Deferred<DepositSuggestions[]>[]>;

  beforeEach(async () => {
    lists = new Map();
    api = new FakeApi().on(listPaymentSuggestions, (p) => {
      const d = deferred<DepositSuggestions[]>();
      lists.set(p.entityId, [...(lists.get(p.entityId) ?? []), d]);
      return d.promise;
    });
    await TestBed.configureTestingModule({ imports: [Host], providers: [{ provide: Api, useValue: api }] }).compileComponents();
  });

  async function render() {
    const fixture = TestBed.createComponent(Host);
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
  const latest = (entity: string) => lists.get(entity)!.at(-1)!;

  it('shows each deposit with its suggestions, best first, and why', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    const region = el.querySelector('section[aria-label="Match payments"]')!;
    expect(region.getAttribute('aria-busy')).toBe('true');
    latest('b').resolve([
      deposit('t1', 'ACH SAMPLE CLIENT', 250000, [
        suggestion(payment('e1', 'Retainer for March 2027')),
        suggestion(payment('e2', 'Retainer for February 2027', { dueDate: '2027-02-01' }), { score: 55, reasons: ['Exact amount', '29 days after the due date'] }),
      ]),
      deposit('t2', 'WIRE', 109000, [
        suggestion(payment('e3', 'Hours Mar 1 – Mar 31, 2027', { kind: 'Hourly', isEstimate: true, amountCents: 100000 }), {
          score: 40,
          closeToEstimate: true,
          canBePartial: false,
          reasons: ['Within 10% of the estimate', '2 days after the due date'],
        }),
      ]),
    ]);
    await update(fixture);

    expect(region.getAttribute('aria-busy')).toBe('false');
    expect(texts(el, 'suggestion-deposit')).toEqual(['ACH SAMPLE CLIENT', 'WIRE']);
    expect(texts(el, 'deposit-amount')).toEqual(['$2,500.00', '$1,090.00']);
    expect(texts(el, 'suggestion-expected')).toEqual(['Retainer for March 2027', 'Retainer for February 2027', 'Hours Mar 1 – Mar 31, 2027']);
    expect(texts(el, 'suggestion-amount')).toEqual(['$2,500.00', '$2,500.00', 'est. $1,000.00']);
    expect(texts(el, 'suggestion-score')).toEqual(['Score 85', 'Score 55', 'Score 40']);
    expect(texts(el, 'suggestion-estimate')).toEqual(['check amount']);
    expect(texts(el, 'suggestion-reason').slice(0, 3)).toEqual([
      'Exact amount',
      'Payer name "SAMPLE CLIENT" in the description',
      '1 day after the due date',
    ]);
  });

  it('confirms in full or in part only after a yes, then reloads and tells the page', async () => {
    const matches: unknown[] = [];
    api.on(matchExpectedPayment, (p) => {
      matches.push(p);
      return payment('e1', 'Retainer for March 2027', { status: 'Received' });
    });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b').resolve([
      deposit('t1', 'ACH SAMPLE CLIENT', 100000, [suggestion(payment('e1', 'Retainer for March 2027'), { canBePartial: true })]),
      deposit('t2', 'WIRE', 250000, [suggestion(payment('e2', 'Retainer for April 2027'))]),
    ]);
    await update(fixture);
    expect(button(el, 'Confirm WIRE as part of Retainer for April 2027')).toBeUndefined();

    button(el, 'Confirm ACH SAMPLE CLIENT as part of Retainer for March 2027').click();
    fixture.detectChanges();
    expect(el.textContent).toContain('Pays part of it?');
    button(el, 'No').click();
    fixture.detectChanges();
    expect(matches).toEqual([]);

    button(el, 'Confirm ACH SAMPLE CLIENT as part of Retainer for March 2027').click();
    fixture.detectChanges();
    button(el, 'Yes, part paid').click();
    await update(fixture);
    expect(matches).toEqual([{ id: 'e1', entityId: 'b', body: { transactionId: 't1', partial: true } }]);
    expect(texts(el, 'match-notice')).toEqual(['Matched ACH SAMPLE CLIENT ($1,000.00) to Retainer for March 2027 as part of it.']);
    expect(fixture.componentInstance.matched).toBe(1);
    expect(lists.get('b')!.length).toBe(2);

    latest('b').resolve([deposit('t2', 'WIRE', 250000, [suggestion(payment('e2', 'Retainer for April 2027'))])]);
    await update(fixture);
    button(el, 'Confirm WIRE as Retainer for April 2027').click();
    fixture.detectChanges();
    button(el, 'Yes, confirm').click();
    await update(fixture);
    expect(matches.at(-1)).toEqual({ id: 'e2', entityId: 'b', body: { transactionId: 't2', partial: false } });
  });

  it('rejects a suggestion after asking, without telling the page anything was matched', async () => {
    const rejects: unknown[] = [];
    api.on(rejectPaymentSuggestion, (p) => {
      rejects.push(p);
      return undefined;
    });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b').resolve([deposit('t1', 'ACH', 250000, [suggestion(payment('e1', 'Retainer for March 2027'))])]);
    await update(fixture);

    button(el, 'Reject ACH as Retainer for March 2027').click();
    fixture.detectChanges();
    button(el, 'Yes, reject').click();
    await update(fixture);
    expect(rejects).toEqual([{ entityId: 'b', body: { transactionId: 't1', expectedPaymentId: 'e1' } }]);
    expect(texts(el, 'match-notice')).toEqual(['ACH ($2,500.00) is not Retainer for March 2027.']);
    expect(fixture.componentInstance.matched).toBe(0);
    latest('b').resolve([]);
    await update(fixture);
    expect(el.textContent).toContain('No deposits to match right now.');
  });

  it('clears the old player’s rows at once and drops their late answer', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b').resolve([deposit('t1', 'ACH', 250000, [suggestion(payment('e1', 'Retainer for March 2027'))])]);
    await update(fixture);
    button(el, 'Reload suggested matches').click();
    await update(fixture);

    fixture.componentInstance.entity.set('p');
    await update(fixture);
    expect(texts(el, 'suggestion-deposit')).toEqual([]);
    latest('p').resolve([deposit('t9', 'PERSONAL DEPOSIT', 5000, [suggestion(payment('e9', 'Rent share', { entityId: 'p' }))])]);
    await settle();
    lists.get('b')![1].resolve([deposit('t1', 'ACH', 250000, [suggestion(payment('e1', 'Retainer for March 2027'))])]);
    await update(fixture);
    expect(texts(el, 'suggestion-deposit')).toEqual(['PERSONAL DEPOSIT']);
  });
});
