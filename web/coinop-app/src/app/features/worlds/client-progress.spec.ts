import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Api } from '../../api/api';
import { listClientProgress } from '../../api/fn/clients/list-client-progress';
import { ClientProgressResponse } from '../../api/models/client-progress-response';
import { ContractProgressResponse } from '../../api/models/contract-progress-response';
import { deferred, Deferred, FakeApi, settle } from '../../testing/fake-api';
import { overdue } from '../../testing/needs-you-fixtures';
import { ClientProgress } from './client-progress';

function contract(id: string, title: string, over: Partial<ContractProgressResponse> = {}): ContractProgressResponse {
  return {
    contractId: id, clientId: 'c1', entityId: 'b', title, status: 'Active', startDate: '2027-01-01', termEnd: '2027-12-31',
    expectedToDateCents: 300000, receivedToDateCents: 140000, toDateIsEstimate: false, notEstimatedCount: 0, receivedCents: 140000,
    termExpectedCents: 1100000, termIsEstimate: false, overdueCount: 0, overdueCents: 0, overdue: [], ...over,
  };
}

function progress(clientId: string, contracts: ContractProgressResponse[], over: Partial<ClientProgressResponse> = {}): ClientProgressResponse {
  return {
    clientId, entityId: 'b', clientName: 'Sample Client', expectedToDateCents: 350000, receivedToDateCents: 140000, toDateIsEstimate: false,
    receivedCents: 140000, overdueCount: 0, overdueCents: 0, contracts, overdue: [], ...over,
  };
}

@Component({
  imports: [ClientProgress],
  template: `<co-client-progress [entityId]="entity()" [clientId]="client()" clientName="Sample Client" [version]="version()" />`,
})
class Host {
  readonly entity = signal('b');
  readonly client = signal('c1');
  readonly version = signal(0);
}

describe('ClientProgress (#41)', () => {
  let loads: { params: { entityId: string; clientId: string }; answer: Deferred<ClientProgressResponse[]> }[];

  beforeEach(async () => {
    loads = [];
    const api = new FakeApi().on(listClientProgress, (params) => {
      const answer = deferred<ClientProgressResponse[]>();
      loads.push({ params, answer });
      return answer.promise;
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
  const bars = (el: HTMLElement) =>
    Array.from(el.querySelectorAll('[role="progressbar"]')).map((b) => [b.getAttribute('aria-label'), b.getAttribute('aria-valuenow'), b.getAttribute('aria-valuetext')]);

  it('shows the client total, each contract to date and over its term, and highlights the overdue payments', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    expect(loads[0].params).toEqual({ entityId: 'b', clientId: 'c1' });
    expect(el.querySelector('section')!.getAttribute('aria-busy')).toBe('true');

    loads[0].answer.resolve([
      progress('c1', [
        contract('k1', 'Retainer', {
          overdueCount: 2,
          overdueCents: 160000,
          overdue: [overdue('e1', 'Retainer for February 2027', 68, 60000), overdue('e2', 'Retainer for April 2027', 9, 100000)],
        }),
        contract('k2', 'Open hourly', {
          termEnd: null, termExpectedCents: null, expectedToDateCents: 200000, receivedToDateCents: 0, receivedCents: 50000,
          toDateIsEstimate: true, notEstimatedCount: 1,
        }),
      ], { overdueCount: 2, overdueCents: 160000 }),
    ]);
    await update(fixture);

    expect(el.querySelector('section')!.getAttribute('aria-busy')).toBe('false');
    expect(bars(el)).toEqual([
      ['All contracts to date', '40', '$1,400.00 of $3,500.00 received'],
      ['To date', '47', '$1,400.00 of $3,000.00 received'],
      ['Term to Dec 31, 2027', '13', '$1,400.00 of $11,000.00 received'],
      ['To date', '0', '$0.00 of est. $2,000.00 received'],
    ]);
    expect(texts(el, 'client-overdue')).toEqual(['2 overdue, $1,600.00 still to come']);
    expect(texts(el, 'contract-progress-title')).toEqual(['Retainer', 'Open hourly']);
    expect(texts(el, 'overdue-label')).toEqual(['Retainer for February 2027', 'Retainer for April 2027']);
    expect(texts(el, 'overdue-days')).toEqual(['68 days overdue', '9 days overdue']);
    expect(texts(el, 'overdue-amount')).toEqual(['$600.00', '$1,000.00']);
    expect(texts(el, 'term-unknown')).toEqual(['Open-ended: no total for the term.']);
    expect(texts(el, 'received-ahead')).toEqual(['$500.00 received ahead of its due date']);
    expect(el.textContent).toContain('1 not estimated (no expected hours)');
  });

  it('says so when the client has no signed contracts', async () => {
    const fixture = await render();
    loads[0].answer.resolve([progress('c1', [], { expectedToDateCents: 0, receivedToDateCents: 0, receivedCents: 0 })]);
    await update(fixture);
    expect(texts(fixture.nativeElement, 'progress-empty')).toEqual(['No signed contracts yet, so nothing is expected.']);
  });

  it('loads again when the page bumps the version, and drops another client’s late answer', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    loads[0].answer.resolve([progress('c1', [contract('k1', 'Retainer')])]);
    await update(fixture);

    fixture.componentInstance.version.set(1);
    await update(fixture);
    expect(loads.length).toBe(2);
    // The figures stay up while the same client's load again.
    expect(texts(el, 'contract-progress-title')).toEqual(['Retainer']);

    fixture.componentInstance.client.set('c2');
    await update(fixture);
    expect(loads[2].params).toEqual({ entityId: 'b', clientId: 'c2' });
    expect(texts(el, 'contract-progress-title')).toEqual([]);
    loads[2].answer.resolve([progress('c2', [contract('k9', 'Other client')])]);
    await settle();
    loads[1].answer.resolve([progress('c1', [contract('k1', 'Retainer late')])]);
    await update(fixture);
    expect(texts(el, 'contract-progress-title')).toEqual(['Other client']);
  });

  it('shows a note when the figures can’t be loaded', async () => {
    const fixture = await render();
    loads[0].answer.reject(new Error('down'));
    await update(fixture);
    expect((fixture.nativeElement as HTMLElement).querySelector('[role="alert"]')?.textContent?.trim()).toBe('Could not load the income figures.');
  });
});
