import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Api } from '../../api/api';
import { getRenewalCalendar } from '../../api/fn/clients/get-renewal-calendar';
import { RenewalCalendarResponse } from '../../api/models/renewal-calendar-response';
import { deferred, Deferred, FakeApi, settle } from '../../testing/fake-api';
import { calendar, calendarEntry } from '../../testing/needs-you-fixtures';
import { RenewalCalendar } from './renewal-calendar';

@Component({
  imports: [RenewalCalendar],
  template: `<co-renewal-calendar [entityId]="entity()" [version]="version()" />`,
})
class Host {
  readonly entity = signal('b');
  readonly version = signal(0);
}

describe('RenewalCalendar (#41)', () => {
  let loads: { entityId: string; answer: Deferred<RenewalCalendarResponse> }[];

  beforeEach(async () => {
    loads = [];
    const api = new FakeApi().on(getRenewalCalendar, (p) => {
      const answer = deferred<RenewalCalendarResponse>();
      loads.push({ entityId: p.entityId, answer });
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

  const texts = (el: HTMLElement, id: string) => Array.from(el.querySelectorAll(`[data-testid="${id}"]`)).map((t) => t.textContent?.replace(/\s+/g, ' ').trim());

  it('lists contract ends and milestones by month, each with its client and when', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('section')!.getAttribute('aria-busy')).toBe('true');
    loads[0].answer.resolve(
      calendar([
        calendarEntry('k1', 21, { date: '2027-03-31', contractTitle: 'Retainer', label: 'Retainer' }),
        calendarEntry('k2', 21, { date: '2027-03-31', kind: 'MilestoneDue', label: 'Launch', contractTitle: 'Project', clientName: 'Sample Client Two', amountCents: 400000, canRenew: false }),
        calendarEntry('k3', 1, { date: '2027-06-01', contractTitle: 'Support', label: 'Support' }),
      ]),
    );
    await update(fixture);

    expect(el.querySelector('section')!.getAttribute('aria-busy')).toBe('false');
    expect(texts(el, 'calendar-month')).toEqual(['March 2027', 'June 2027']);
    expect(Array.from(el.querySelectorAll('ul')).map((u) => u.getAttribute('aria-label'))).toEqual(['March 2027', 'June 2027']);
    expect(texts(el, 'calendar-kind')).toEqual(['Contract ends', 'Milestone due', 'Contract ends']);
    expect(texts(el, 'calendar-label')).toEqual(['Retainer', 'Launch', 'Support']);
    expect(texts(el, 'calendar-client')).toEqual(['Sample Client', 'Sample Client Two · Project', 'Sample Client']);
    expect(texts(el, 'calendar-amount')).toEqual(['$4,000.00']);
    expect(texts(el, 'calendar-when')).toEqual(['in 21 days', 'in 21 days', 'tomorrow']);
    expect(el.textContent).toContain('from Dec 30, 2026 to Dec 30, 2027');
  });

  it('shows an active contract past its end date first: ended how long ago, renew it or end it', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    loads[0].answer.resolve(
      calendar([
        calendarEntry('k9', -12, { date: '2026-12-18', kind: 'ContractLapsed', contractTitle: 'Old retainer', label: 'Old retainer' }),
        calendarEntry('k1', 21, { date: '2027-01-20', contractTitle: 'Retainer', label: 'Retainer' }),
      ]),
    );
    await update(fixture);

    expect(texts(el, 'calendar-month')).toEqual(['Past their end date', 'January 2027']);
    expect(texts(el, 'calendar-kind')).toEqual(['Past its end date', 'Contract ends']);
    expect(texts(el, 'calendar-when')).toEqual(['ended 12 days ago', 'in 21 days']);
    expect(texts(el, 'calendar-lapsed')).toEqual(['still active: renew it or end it']);
  });

  it('says so when nothing ends or falls due', async () => {
    const fixture = await render();
    loads[0].answer.resolve(calendar([]));
    await update(fixture);
    expect(texts(fixture.nativeElement, 'calendar-empty')).toEqual(['Nothing ends or falls due in the next 12 months.']);
  });

  it('clears the old player’s dates at once, drops their late answer, and loads again on a new version', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    loads[0].answer.resolve(calendar([calendarEntry('k1', 3, { label: 'Acme one' })]));
    await update(fixture);
    fixture.componentInstance.version.set(1);
    await update(fixture);
    expect(loads.map((l) => l.entityId)).toEqual(['b', 'b']);
    expect(texts(el, 'calendar-label')).toEqual(['Acme one']);

    fixture.componentInstance.entity.set('p');
    await update(fixture);
    expect(texts(el, 'calendar-label')).toEqual([]);
    loads[2].answer.resolve(calendar([calendarEntry('k9', 3, { label: 'Personal one' })]));
    await settle();
    loads[1].answer.resolve(calendar([calendarEntry('k1', 3, { label: 'Acme late' })]));
    await update(fixture);
    expect(texts(el, 'calendar-label')).toEqual(['Personal one']);
  });
});
