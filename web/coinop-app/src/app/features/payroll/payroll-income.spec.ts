import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Api } from '../../api/api';
import { listClientProgress } from '../../api/fn/clients/list-client-progress';
import { getIncomeVersusPayroll } from '../../api/fn/payroll/get-income-versus-payroll';
import { ClientProgressResponse } from '../../api/models/client-progress-response';
import { EntityResponse } from '../../api/models/entity-response';
import { IncomeMonth } from '../../api/models/income-month';
import { IncomeVersusPayroll } from '../../api/models/income-versus-payroll';
import { SessionStore } from '../../core/session.store';
import { deferred, Deferred, FakeApi, settle } from '../../testing/fake-api';
import { contractNames, toDateLabel } from './payroll';
import { PayrollIncome } from './payroll-income';

const BUSINESS: EntityResponse = { id: 'b', kind: 'Business', name: 'Acme LLC', playerLabel: 'P1' };
const PERSONAL: EntityResponse = { id: 'p', kind: 'Personal', name: 'Personal', playerLabel: 'P2' };

function month(m: string, income: number, cost: number): IncomeMonth {
  return {
    month: m,
    payments: income ? 1 : 0,
    incomeCents: income,
    payRuns: cost ? 1 : 0,
    grossCents: cost,
    employerTaxesCents: 0,
    feesCents: 0,
    payrollCostCents: cost,
    leftCents: income - cost,
  };
}

function view(
  entityId: string,
  year: number,
  over: Partial<IncomeVersusPayroll> = {},
): IncomeVersusPayroll {
  return {
    entityId,
    year,
    through: `${year}-02-10`,
    months: [month(`${year}-01`, 500000, 219800), month(`${year}-02`, 0, 219800)],
    toDate: month(String(year), 500000, 439600),
    contracts: [
      {
        contractId: 'k1',
        clientId: 'c1',
        payments: 1,
        incomeCents: 400000,
        payrollShareCents: 351680,
        leftAfterShareCents: 48320,
      },
      {
        contractId: 'gone',
        clientId: 'c2',
        payments: 1,
        incomeCents: 100000,
        payrollShareCents: 87920,
        leftAfterShareCents: 12080,
      },
    ],
    years: [year, 2020],
    ...over,
  };
}

function progress(): ClientProgressResponse[] {
  return [
    {
      clientId: 'c1',
      entityId: 'b',
      clientName: 'Sample Client',
      expectedToDateCents: 0,
      receivedToDateCents: 0,
      toDateIsEstimate: false,
      receivedCents: 0,
      overdueCount: 0,
      overdueCents: 0,
      overdue: [],
      contracts: [
        {
          contractId: 'k1',
          clientId: 'c1',
          entityId: 'b',
          title: 'Sample retainer',
        } as ClientProgressResponse['contracts'][number],
      ],
    },
  ];
}

describe('payroll income helpers (#44)', () => {
  it('names contracts by id from Worlds, and labels the last row', () => {
    const names = contractNames(progress());
    expect(names.get('k1')).toEqual({ title: 'Sample retainer', clientName: 'Sample Client' });
    expect(names.has('gone')).toBe(false);
    expect(toDateLabel(2031, '2031-12-31')).toBe('Year 2031');
    expect(toDateLabel(2031, '2031-03-10')).toBe('Year to date');
    expect(toDateLabel(2032, null)).toBe('Year to date');
  });
});

@Component({
  imports: [PayrollIncome],
  template: `<co-payroll-income
    [entity]="entity()"
    [year]="year()"
    [refresh]="refresh()"
    (years)="years.set($event)"
  />`,
})
class Host {
  readonly entity = signal(BUSINESS);
  readonly year = signal(2031);
  readonly refresh = signal(0);
  readonly years = signal<number[]>([]);
}

describe('PayrollIncome', () => {
  let api: FakeApi;
  let answers: Map<string, Deferred<IncomeVersusPayroll>[]>;
  let session: SessionStore;

  beforeEach(async () => {
    localStorage.clear();
    answers = new Map();
    api = new FakeApi()
      .on(getIncomeVersusPayroll, (p) => {
        const d = deferred<IncomeVersusPayroll>();
        const key = `${p.entityId}/${p.year}`;
        answers.set(key, [...(answers.get(key) ?? []), d]);
        return d.promise;
      })
      .on(listClientProgress, () => progress());
    await TestBed.configureTestingModule({
      imports: [Host],
      providers: [{ provide: Api, useValue: api }],
    }).compileComponents();
    session = TestBed.inject(SessionStore);
    session.me.set({ displayName: 'Owner', tenantId: 't', entities: [BUSINESS, PERSONAL] });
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

  const texts = (el: HTMLElement, id: string) =>
    Array.from(el.querySelectorAll(`[data-testid="${id}"]`)).map((t) => t.textContent?.trim());
  const latest = (key: string) => answers.get(key)!.at(-1)!;

  it('shows the player’s income against payroll by month and by contract, and the years it has', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    const region = el.querySelector('section[aria-label="Contract income and payroll for 2031"]')!;
    expect(region.getAttribute('aria-busy')).toBe('true');
    expect(api.calls.find((c) => c.fn === getIncomeVersusPayroll)!.params).toEqual({
      entityId: 'b',
      year: 2031,
    });
    expect(api.calls.find((c) => c.fn === listClientProgress)!.params).toEqual({ entityId: 'b' });

    latest('b/2031').resolve(view('b', 2031));
    await update(fixture);
    expect(region.getAttribute('aria-busy')).toBe('false');
    expect(texts(el, 'income-month')).toEqual(['January', 'February', 'Year to date']);
    expect(texts(el, 'income-month-income')).toEqual(['$5,000.00', '$0.00', '$5,000.00']);
    expect(texts(el, 'income-month-cost')).toEqual(['$2,198.00', '$2,198.00', '$4,396.00']);
    expect(texts(el, 'income-month-left')).toEqual(['$2,802.00', '-$2,198.00', '$604.00']);
    expect(texts(el, 'todate-income')).toEqual(['$5,000.00']);
    expect(texts(el, 'todate-cost')).toEqual(['$4,396.00']);
    expect(texts(el, 'todate-left')).toEqual(['$604.00']);
    expect(texts(el, 'income-contract')).toEqual([
      'Sample retainer',
      'A contract no longer listed',
    ]);
    expect(texts(el, 'income-client')).toEqual(['Sample Client']);
    expect(texts(el, 'income-contract-share')).toEqual(['$3,516.80', '$879.20']);
    expect(texts(el, 'income-contract-left')).toEqual(['$483.20', '$120.80']);
    expect(el.querySelector('[data-testid="income-intro"]')!.textContent).toContain(
      'Figures for Acme LLC only, through Feb 10, 2031.',
    );
    expect(fixture.componentInstance.years()).toEqual([2031, 2020]);
  });

  it('says the heading in the current mode’s words', async () => {
    session.arcadeMode.set(true);
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('h3')!.textContent?.trim()).toBe('Where the contract coins go in 2031');
    expect(el.querySelector('[data-testid="income-intro"]')!.textContent).toContain(
      'matched in Worlds',
    );
    session.arcadeMode.set(false);
    await update(fixture);
    expect(el.querySelector('h3')!.textContent?.trim()).toBe('Contract income and payroll in 2031');
    expect(el.querySelector('[data-testid="income-intro"]')!.textContent).toContain(
      'matched in Clients',
    );
  });

  it('clears the figures when the player changes, and drops an older player’s late answer', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b/2031').resolve(view('b', 2031));
    await update(fixture);
    expect(texts(el, 'income-contract')).toHaveLength(2);

    fixture.componentInstance.refresh.set(1);
    await update(fixture);
    // The Business figures load again; meanwhile the rows are cleared.
    expect(texts(el, 'income-contract')).toEqual([]);
    fixture.componentInstance.entity.set(PERSONAL);
    await update(fixture);
    latest('p/2031').resolve(
      view('p', 2031, {
        contracts: [],
        toDate: month('2031', 0, 1000),
        months: [month('2031-01', 0, 1000)],
      }),
    );
    await settle();
    answers.get('b/2031')!.at(-1)!.resolve(view('b', 2031));
    await update(fixture);

    expect(texts(el, 'income-contract')).toEqual([]);
    expect(texts(el, 'todate-cost')).toEqual(['$10.00']);
    expect(el.querySelector('[data-testid="income-intro"]')!.textContent).toContain(
      'Figures for Personal only',
    );
    expect(
      el.querySelector('table[aria-label="Contract income by contract"]')!.textContent,
    ).toContain('No contract income received in 2031 to date.');
  });

  it('labels a whole past year, and shows a failure plainly', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b/2031').resolve(view('b', 2031, { through: '2031-12-31' }));
    await update(fixture);
    expect(texts(el, 'income-month').at(-1)).toBe('Year 2031');

    fixture.componentInstance.year.set(2030);
    await update(fixture);
    latest('b/2030').reject(new Error('down'));
    await update(fixture);
    expect(el.querySelector('[role="alert"]')!.textContent?.trim()).toBe(
      'Could not load contract income and payroll.',
    );
  });
});
