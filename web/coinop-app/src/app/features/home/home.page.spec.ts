import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { Api } from '../../api/api';
import { listModules } from '../../api/fn/coin-op/list-modules';
import { listIntakeResults } from '../../api/fn/documents/list-intake-results';
import { getMonthSummary } from '../../api/fn/ledger/get-month-summary';
import { listTransactionMonths } from '../../api/fn/ledger/list-transaction-months';
import { getLivesAtRisk } from '../../api/fn/subscriptions/get-lives-at-risk';
import { LivesAtRiskResponse } from '../../api/models/lives-at-risk-response';
import { MonthSummaryResponse } from '../../api/models/month-summary-response';
import { SessionStore } from '../../core/session.store';
import { deferred, Deferred, FakeApi, settle } from '../../testing/fake-api';
import { HomePage } from './home.page';
import { thisMonth } from './home';
import { NeedsYouPanel } from './needs-you.panel';

/** The week panel asks every player's modules; it has its own tests, so it stays out of these. */
@Component({ selector: 'co-needs-you', template: '' })
class NoNeedsYou {}

const PERSONAL = { id: 'p', kind: 'Personal', name: 'Personal', playerLabel: 'P1' };
const BUSINESS = { id: 'b', kind: 'Business', name: 'Acme LLC', playerLabel: 'P2' };
const EARLIER = '2020-01';

function summary(entityId: string, month: string, inCents: number): MonthSummaryResponse {
  return { entityId, month, inCents, outCents: 0, netCents: inCents, transfersCents: 0, hasActivity: true };
}

function atRisk(entityId: string): LivesAtRiskResponse {
  return { entityId, lives: [], drainedCount: 0, renewingCount: 0, renewalWindowDays: 7, today: '2026-12-25' };
}

describe('HomePage stale answers', () => {
  let summaries: Map<string, Deferred<MonthSummaryResponse>>;
  let risks: Map<string, Deferred<LivesAtRiskResponse>>;

  beforeEach(async () => {
    localStorage.clear();
    summaries = new Map();
    risks = new Map();
    const api = new FakeApi()
      .on(listModules, () => [])
      .on(listIntakeResults, () => [])
      .on(listTransactionMonths, () => [EARLIER])
      .on(getLivesAtRisk, (p) => {
        const d = deferred<LivesAtRiskResponse>();
        risks.set(p.entityId, d);
        return d.promise;
      })
      .on(getMonthSummary, (p) => {
        const d = deferred<MonthSummaryResponse>();
        summaries.set(`${p.entityId} ${p.month}`, d);
        return d.promise;
      });
    await TestBed.configureTestingModule({
      imports: [HomePage],
      providers: [{ provide: Api, useValue: api }, provideRouter([])],
    })
      .overrideComponent(HomePage, { remove: { imports: [NeedsYouPanel] }, add: { imports: [NoNeedsYou] } })
      .compileComponents();
    const session = TestBed.inject(SessionStore);
    session.me.set({ displayName: 'Owner', tenantId: 't', entities: [PERSONAL, BUSINESS] });
    session.selectPlayer(PERSONAL.id);
  });

  async function render() {
    const fixture = TestBed.createComponent(HomePage);
    fixture.detectChanges();
    await settle();
    // The player's months and lives at risk arrive; the month's figures are left to each test.
    risks.get(PERSONAL.id)!.resolve(atRisk(PERSONAL.id));
    await settle();
    fixture.detectChanges();
    return fixture;
  }

  const moneyIn = (el: HTMLElement) => el.querySelector('[data-testid="home-in"]')?.textContent?.trim() ?? null;
  const pick = (el: HTMLElement, month: string) => {
    const select = el.querySelector('select') as HTMLSelectElement;
    select.value = month;
    select.dispatchEvent(new Event('change'));
  };

  it('shows the month picked last when the earlier month answers late', async () => {
    const fixture = await render();
    const current = summaries.get(`p ${thisMonth()}`)!;

    pick(fixture.nativeElement, EARLIER);
    await settle();
    summaries.get(`p ${EARLIER}`)!.resolve(summary('p', EARLIER, 2200));
    await settle();
    current.resolve(summary('p', thisMonth(), 9900));
    await settle();
    fixture.detectChanges();

    expect(moneyIn(fixture.nativeElement)).toBe('$22.00');
  });

  it("never shows the previous player's month after switching player", async () => {
    const fixture = await render();
    pick(fixture.nativeElement, EARLIER);
    await settle();
    const personalEarlier = summaries.get(`p ${EARLIER}`)!;

    TestBed.inject(SessionStore).selectPlayer(BUSINESS.id);
    fixture.detectChanges();
    await settle();
    summaries.get(`b ${thisMonth()}`)!.resolve(summary('b', thisMonth(), 5000));
    await settle();
    personalEarlier.resolve(summary('p', EARLIER, 2200));
    await settle();
    fixture.detectChanges();

    expect(moneyIn(fixture.nativeElement)).toBe('$50.00');
  });

  it('stops loading once the month picked last answers, though the earlier month never does', async () => {
    const fixture = await render();
    // This month's figures are still on their way when another month is picked.
    pick(fixture.nativeElement, EARLIER);
    await settle();
    summaries.get(`p ${EARLIER}`)!.resolve(summary('p', EARLIER, 2200));
    await settle();
    fixture.detectChanges();

    const el = fixture.nativeElement as HTMLElement;
    expect(moneyIn(el)).toBe('$22.00');
    expect(el.querySelector('[data-testid="home-drained-count"]')).not.toBeNull();
    expect(el.textContent).not.toContain('Loading…');
  });

  it('clears the old figures and shows loading while another month loads', async () => {
    const fixture = await render();
    summaries.get(`p ${thisMonth()}`)!.resolve(summary('p', thisMonth(), 9900));
    await settle();
    fixture.detectChanges();
    expect(moneyIn(fixture.nativeElement)).toBe('$99.00');

    pick(fixture.nativeElement, EARLIER);
    fixture.detectChanges();

    expect(moneyIn(fixture.nativeElement)).toBeNull();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('Loading…');
  });
});
