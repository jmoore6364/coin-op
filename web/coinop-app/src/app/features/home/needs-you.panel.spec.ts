import { TestBed } from '@angular/core/testing';
import { provideRouter, Router } from '@angular/router';
import { Component } from '@angular/core';
import { Api } from '../../api/api';
import { listDeadlines } from '../../api/fn/deadlines/list-deadlines';
import { listReceipts } from '../../api/fn/documents/list-receipts';
import { listVaultDocuments } from '../../api/fn/documents/list-vault-documents';
import { getReceiptToDo } from '../../api/fn/ledger/get-receipt-to-do';
import { getLivesAtRisk } from '../../api/fn/subscriptions/get-lives-at-risk';
import { getRenewalCalendar } from '../../api/fn/clients/get-renewal-calendar';
import { listClientProgress } from '../../api/fn/clients/list-client-progress';
import { DeadlineResponse } from '../../api/models/deadline-response';
import { SessionStore } from '../../core/session.store';
import { deferred, Deferred, FakeApi, settle } from '../../testing/fake-api';
import { calendar, calendarEntry, charge, clientProgress, deadline, life, overdue, receipt, vaultDoc } from '../../testing/needs-you-fixtures';
import { NeedsYouPanel } from './needs-you.panel';

const PERSONAL = { id: 'p', kind: 'Personal', name: 'Personal', playerLabel: 'P1' };
const BUSINESS = { id: 'b', kind: 'Business', name: 'Acme LLC', playerLabel: 'P2' };

@Component({ selector: 'co-blank', template: '' })
class Blank {}

function todo(entityId: string, charges: ReturnType<typeof charge>[] = []) {
  return { entityId, month: '2026-12', daysBefore: 0, daysAfter: 5, receipts: [], charges };
}

function atRisk(entityId: string, lives: ReturnType<typeof life>[]) {
  return { entityId, lives, drainedCount: 0, renewingCount: 0, renewalWindowDays: 7, today: '2026-12-30' };
}

describe('NeedsYouPanel', () => {
  let api: FakeApi;

  async function setUp(configure: (api: FakeApi) => void) {
    localStorage.clear();
    api = new FakeApi();
    configure(api);
    await TestBed.configureTestingModule({
      imports: [NeedsYouPanel],
      providers: [{ provide: Api, useValue: api }, provideRouter([{ path: '**', component: Blank }])],
    }).compileComponents();
    const session = TestBed.inject(SessionStore);
    session.me.set({ displayName: 'Owner', tenantId: 't', entities: [PERSONAL, BUSINESS] });
    session.selectPlayer(PERSONAL.id);
    const fixture = TestBed.createComponent(NeedsYouPanel);
    fixture.detectChanges();
    await settle();
    fixture.detectChanges();
    return fixture;
  }

  const rows = (el: HTMLElement) =>
    [...el.querySelectorAll('li')].map((li) => [...li.children].map((c) => c.textContent!.trim()).join(' '));
  const errors = (el: HTMLElement) => [...el.querySelectorAll('[data-testid="needs-you-error"]')].map((e) => e.textContent!.trim());

  function everything(a: FakeApi) {
    a.on(listDeadlines, (p) => (p.entityId === 'b' ? [deadline('tax', -1, { title: 'Sample state filing', isBoss: true })] : [deadline('far', 20)]))
      .on(listVaultDocuments, (p) => (p.entityId === 'p' ? [vaultDoc('lic', 'Expiring', 4)] : []))
      .on(getLivesAtRisk, (p) => atRisk(p.entityId, p.entityId === 'p' ? [life('gym', true, null, 2500)] : [life('music', false, 2, 999)]))
      .on(listReceipts, (p) => (p.entityId === 'b' ? [receipt('r1', 'NeedsReview')] : [receipt('r2', 'Confirmed')]))
      // Acme has two charges still waiting for a receipt (and one marked as needing none); Personal has none.
      .on(getReceiptToDo, (p) => todo(p.entityId, p.entityId === 'b' ? [charge('c1'), charge('c2'), charge('c3', true)] : [charge('c4', true)]));
    worlds(a);
  }

  /** Worlds (#41): Acme has an overdue retainer and a contract ending in 3 days; Personal has nothing. */
  function worlds(a: FakeApi) {
    a.on(listClientProgress, (p) => (p.entityId === 'b' ? [clientProgress('Sample Client', [overdue('e1', 'Retainer for November 2026', 5, 250000)])] : []))
      .on(getRenewalCalendar, (p) => calendar(p.entityId === 'b' ? [calendarEntry('k1', 3, { contractTitle: 'Sample retainer' }), calendarEntry('k2', 40)] : []));
  }


  it('asks every module for every player, and lists items from both players labelled by player', async () => {
    const fixture = await setUp(everything);
    const el = fixture.nativeElement as HTMLElement;

    for (const fn of [listDeadlines, listVaultDocuments, getLivesAtRisk, listReceipts, getReceiptToDo, listClientProgress, getRenewalCalendar]) {
      expect(api.calls.filter((c) => c.fn === fn).map((c) => c.params.entityId).sort()).toEqual(['b', 'p']);
    }
    expect(api.calls.find((c) => c.fn === listDeadlines)!.params.status).toBe('Open');

    expect(rows(el)).toEqual([
      'Acme LLC Worlds Sample Client: Retainer for November 2026 5 days overdue $2,500.00',
      'Acme LLC Levels Sample state filing Boss 1 day overdue',
      'Acme LLC Lives Vendor music renews in 2 days $9.99',
      'Acme LLC Worlds Sample Client: Sample retainer ends in 3 days',
      'Personal Inventory Doc lic expires in 4 days',
      'Acme LLC Tickets 1 receipt to check waiting for you',
      'Acme LLC Tickets 2 charges waiting for a receipt this month',
      'Personal Lives Vendor gym drained $25.00',
    ]);
    expect(el.querySelector('section')!.getAttribute('aria-busy')).toBe('false');
    expect(errors(el)).toEqual([]);
    // Amounts are each item's own: nothing is added up.
    expect([...el.querySelectorAll('[data-testid="needs-you-amount"]')].map((e) => e.textContent!.trim())).toEqual(['$2,500.00', '$9.99', '$25.00']);
  });

  it('uses plain words when arcade mode is off', async () => {
    const fixture = await setUp(everything);
    TestBed.inject(SessionStore).arcadeMode.set(false);
    fixture.detectChanges();
    const all = rows(fixture.nativeElement);
    expect(all[0]).toBe('Acme LLC Clients Sample Client: Retainer for November 2026 5 days overdue $2,500.00');
    expect(all[1]).toBe('Acme LLC Deadlines Sample state filing Biggest 1 day overdue');
    expect(all[6]).toBe('Acme LLC Receipts 2 charges waiting for a receipt this month');
    expect(all[7]).toBe('Personal Subscriptions Vendor gym unused 60+ days $25.00');
  });

  it('shows the rest, with a note, when one source fails', async () => {
    const fixture = await setUp((a) => {
      everything(a);
      a.on(getLivesAtRisk, (p) => (p.entityId === 'b' ? Promise.reject(new Error('down')) : atRisk('p', [life('gym', true, null)])));
    });
    const el = fixture.nativeElement as HTMLElement;
    expect(rows(el)).toHaveLength(7);
    expect(rows(el).some((r) => r.includes('Vendor music'))).toBe(false);
    expect(rows(el).some((r) => r.includes('Vendor gym'))).toBe(true);
    expect(errors(el)).toEqual(['Could not load Lives for Acme LLC.']);
  });

  it('says so when nothing needs the owner this week', async () => {
    const fixture = await setUp((a) =>
      a.on(listDeadlines, () => [deadline('far', 30)])
        .on(listVaultDocuments, () => [vaultDoc('ok', 'Current', null)])
        .on(getLivesAtRisk, (p) => atRisk(p.entityId, []))
        .on(listReceipts, () => [])
        .on(getReceiptToDo, (p) => todo(p.entityId, [charge('done', true)]))
        .on(listClientProgress, () => [clientProgress('Sample Client', [])])
        .on(getRenewalCalendar, () => calendar([calendarEntry('later', 30)])),
    );
    const el = fixture.nativeElement as HTMLElement;
    expect(rows(el)).toEqual([]);
    expect(el.querySelector('[data-testid="needs-you-empty"]')?.textContent?.trim()).toBe('Nothing needs you this week.');
  });

  it('notes a failed renewal calendar under Worlds and keeps the overdue payments', async () => {
    const fixture = await setUp((a) => {
      everything(a);
      a.on(getRenewalCalendar, (p) => (p.entityId === 'b' ? Promise.reject(new Error('down')) : calendar([])));
    });
    const el = fixture.nativeElement as HTMLElement;
    expect(rows(el).some((r) => r.includes('ends in 3 days'))).toBe(false);
    expect(rows(el).some((r) => r.includes('Retainer for November 2026'))).toBe(true);
    expect(errors(el)).toEqual(['Could not load Worlds for Acme LLC.']);
  });

  it('opens an overdue payment on the Worlds page with its player selected', async () => {
    const fixture = await setUp(everything);
    const el = fixture.nativeElement as HTMLElement;
    const link = el.querySelector('a[aria-label="Open Sample Client: Retainer for November 2026 for Acme LLC"]') as HTMLAnchorElement;
    expect(link.getAttribute('href')).toBe('/worlds');
    link.click();
    await settle();
    expect(TestBed.inject(SessionStore).activeEntity()?.id).toBe('b');
  });

  it('notes a failed receipt to-do list under Receipts and keeps the rest', async () => {
    const fixture = await setUp((a) => {
      everything(a);
      a.on(getReceiptToDo, (p) => (p.entityId === 'b' ? Promise.reject(new Error('down')) : todo('p')));
    });
    const el = fixture.nativeElement as HTMLElement;
    expect(rows(el).some((r) => r.includes('charges waiting'))).toBe(false);
    expect(rows(el).some((r) => r.includes('1 receipt to check'))).toBe(true);
    expect(errors(el)).toEqual(['Could not load Tickets for Acme LLC.']);
  });

  it('opens the receipts page with the player of the waiting charges selected', async () => {
    const fixture = await setUp(everything);
    const el = fixture.nativeElement as HTMLElement;
    const link = el.querySelector('a[aria-label="Open 2 charges waiting for a receipt for Acme LLC"]') as HTMLAnchorElement;
    expect(link.getAttribute('href')).toBe('/receipts');
    link.click();
    await settle();
    expect(TestBed.inject(SessionStore).activeEntity()?.id).toBe('b');
    expect(TestBed.inject(Router).url).toBe('/receipts');
  });

  it('opens an item with its player selected', async () => {
    const fixture = await setUp(everything);
    const el = fixture.nativeElement as HTMLElement;
    const link = el.querySelector('a[aria-label="Open Sample state filing for Acme LLC"]') as HTMLAnchorElement;
    expect(link.getAttribute('href')).toBe('/levels');
    link.click();
    await settle();
    expect(TestBed.inject(SessionStore).activeEntity()?.id).toBe('b');
    expect(TestBed.inject(Router).url).toBe('/levels');
  });

  it('drops answers for an older list of players and clears old rows while the new set loads', async () => {
    const late: Deferred<DeadlineResponse[]>[] = [];
    let round = 0;
    const fixture = await setUp((a) =>
      a.on(listDeadlines, (p) => {
        if (round === 0 && p.entityId === 'b') {
          const d = deferred<DeadlineResponse[]>();
          late.push(d);
          return d.promise;
        }
        return [deadline(`${p.entityId}${round}`, 1, { title: `Due ${p.entityId} ${round}` })];
      })
        .on(listVaultDocuments, () => [])
        .on(getLivesAtRisk, (p) => atRisk(p.entityId, []))
        .on(listReceipts, () => [])
        .on(getReceiptToDo, (p) => todo(p.entityId))
        .on(listClientProgress, () => [])
        .on(getRenewalCalendar, () => calendar([])),
    );
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('section')!.getAttribute('aria-busy')).toBe('true');

    // The player list changes (a new sign-in answer) before Acme's first answer arrives.
    round = 1;
    TestBed.inject(SessionStore).me.set({ displayName: 'Owner', tenantId: 't', entities: [PERSONAL, BUSINESS] });
    fixture.detectChanges();
    await settle();
    late[0].resolve([deadline('old', 0, { title: 'Stale level' })]);
    await settle();
    fixture.detectChanges();

    expect(rows(el).map((r) => r.split(' Levels ')[1])).toEqual(['Due b 1 1 day left', 'Due p 1 1 day left']);
  });
});
