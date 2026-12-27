import { TestBed } from '@angular/core/testing';
import { Api } from '../../api/api';
import { getCategories } from '../../api/fn/ledger/get-categories';
import { getCategoryTotals } from '../../api/fn/ledger/get-category-totals';
import { listTransactionMonths } from '../../api/fn/ledger/list-transaction-months';
import { listTransactions } from '../../api/fn/ledger/list-transactions';
import { listSubscriptions } from '../../api/fn/subscriptions/list-subscriptions';
import { CategoryTotalsResponse } from '../../api/models/category-totals-response';
import { TransactionResponse } from '../../api/models/transaction-response';
import { SessionStore } from '../../core/session.store';
import { deferred, Deferred, FakeApi, settle } from '../../testing/fake-api';
import { TransactionList } from './transaction-list';

const PERSONAL = { id: 'p', kind: 'Personal', name: 'Personal', playerLabel: 'P1' };
const BUSINESS = { id: 'b', kind: 'Business', name: 'Acme LLC', playerLabel: 'P2' };

function tx(entityId: string, description: string, month: string): TransactionResponse {
  return {
    id: `${entityId}-${month}`,
    entityId,
    homeEntityId: entityId,
    accountId: 'acc',
    accountName: 'Checking',
    accountLast4: '1234',
    amountCents: -1500,
    description,
    lines: [],
    period: month,
    postedOn: `${month}-05`,
  };
}

function totals(entityId: string, month: string): CategoryTotalsResponse {
  return { entityId, month, inCents: 0, outCents: 1500, categories: [] };
}

describe('TransactionList stale answers', () => {
  let api: FakeApi;
  /** Held-back transaction lists, by "entity month". */
  let lists: Map<string, Deferred<TransactionResponse[]>>;

  beforeEach(async () => {
    localStorage.clear();
    lists = new Map();
    api = new FakeApi()
      .on(listTransactionMonths, () => ['2026-12', '2026-11'])
      .on(getCategories, () => ({ categories: [] }))
      .on(listSubscriptions, () => [])
      .on(getCategoryTotals, (p) => totals(p.entityId, p.month))
      .on(listTransactions, (p) => {
        const d = deferred<TransactionResponse[]>();
        lists.set(`${p.entityId} ${p.month}`, d);
        return d.promise;
      });
    await TestBed.configureTestingModule({
      imports: [TransactionList],
      providers: [{ provide: Api, useValue: api }],
    }).compileComponents();
    const session = TestBed.inject(SessionStore);
    session.me.set({ displayName: 'Owner', tenantId: 't', entities: [PERSONAL, BUSINESS] });
    session.selectPlayer(PERSONAL.id);
  });

  async function render() {
    const fixture = TestBed.createComponent(TransactionList);
    fixture.componentRef.setInput('accounts', []);
    fixture.detectChanges();
    await settle();
    fixture.detectChanges();
    return fixture;
  }

  const rows = (el: HTMLElement) =>
    Array.from(el.querySelectorAll('table[aria-label="Transactions"] tbody td[title]')).map((td) => td.getAttribute('title'));

  it("never shows the previous player's transactions when they answer after the new player's", async () => {
    const fixture = await render();
    const personal = lists.get('p 2026-12')!;

    TestBed.inject(SessionStore).selectPlayer(BUSINESS.id);
    fixture.detectChanges();
    await settle();
    lists.get('b 2026-12')!.resolve([tx('b', 'Business hosting', '2026-12')]);
    await settle();
    // Personal's list comes back last.
    personal.resolve([tx('p', 'Personal groceries', '2026-12')]);
    await settle();
    fixture.detectChanges();

    expect(rows(fixture.nativeElement)).toEqual(['Business hosting']);
  });

  it("drops a month still loading for the previous player once another player is picked", async () => {
    const fixture = await render();
    lists.get('p 2026-12')!.resolve([tx('p', 'Personal December', '2026-12')]);
    await settle();
    fixture.detectChanges();

    // Pick another month for Personal, then switch player before it answers.
    const month = fixture.nativeElement.querySelector('select') as HTMLSelectElement;
    month.value = '2026-11';
    month.dispatchEvent(new Event('change'));
    await settle();
    const personalNovember = lists.get('p 2026-11')!;

    TestBed.inject(SessionStore).selectPlayer(BUSINESS.id);
    fixture.detectChanges();
    await settle();
    personalNovember.resolve([tx('p', 'Personal November', '2026-11')]);
    await settle();
    fixture.detectChanges();

    expect(rows(fixture.nativeElement)).not.toContain('Personal November');
    lists.get('b 2026-11')!.resolve([tx('b', 'Business November', '2026-11')]);
    await settle();
    fixture.detectChanges();
    expect(rows(fixture.nativeElement)).toEqual(['Business November']);
  });

  it('shows the month picked last when an earlier month answers late', async () => {
    const fixture = await render();
    const december = lists.get('p 2026-12')!;

    const month = fixture.nativeElement.querySelector('select') as HTMLSelectElement;
    month.value = '2026-11';
    month.dispatchEvent(new Event('change'));
    await settle();
    lists.get('p 2026-11')!.resolve([tx('p', 'Personal November', '2026-11')]);
    await settle();
    december.resolve([tx('p', 'Personal December', '2026-12')]);
    await settle();
    fixture.detectChanges();

    expect(rows(fixture.nativeElement)).toEqual(['Personal November']);
    expect(fixture.nativeElement.querySelector('[aria-label="Category totals"]')).not.toBeNull();
  });

  it('takes the old rows down while another month loads, so none can be acted on', async () => {
    const fixture = await render();
    lists.get('p 2026-12')!.resolve([tx('p', 'Personal December', '2026-12')]);
    await settle();
    fixture.detectChanges();
    expect(rows(fixture.nativeElement)).toEqual(['Personal December']);

    const month = fixture.nativeElement.querySelector('select') as HTMLSelectElement;
    month.value = '2026-11';
    month.dispatchEvent(new Event('change'));
    await settle();
    fixture.detectChanges();
    // November hasn't answered: December's rows are gone and the list says it is loading.
    expect(rows(fixture.nativeElement)).toEqual([]);
    expect(fixture.nativeElement.textContent).toContain('Loading…');

    lists.get('p 2026-11')!.resolve([tx('p', 'Personal November', '2026-11')]);
    await settle();
    fixture.detectChanges();
    expect(rows(fixture.nativeElement)).toEqual(['Personal November']);
  });

  it("does not show an error from the previous player's load", async () => {
    const fixture = await render();
    const personal = lists.get('p 2026-12')!;

    TestBed.inject(SessionStore).selectPlayer(BUSINESS.id);
    fixture.detectChanges();
    await settle();
    lists.get('b 2026-12')!.resolve([tx('b', 'Business hosting', '2026-12')]);
    personal.reject(new Error('offline'));
    await settle();
    fixture.detectChanges();

    expect(fixture.nativeElement.querySelector('[role="alert"]')).toBeNull();
    expect(rows(fixture.nativeElement)).toEqual(['Business hosting']);
  });
});
