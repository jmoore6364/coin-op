import { TestBed } from '@angular/core/testing';
import { Api } from '../../api/api';
import { completeDeadline } from '../../api/fn/deadlines/complete-deadline';
import { createDeadline } from '../../api/fn/deadlines/create-deadline';
import { deleteDeadline } from '../../api/fn/deadlines/delete-deadline';
import { listDeadlines } from '../../api/fn/deadlines/list-deadlines';
import { skipDeadline } from '../../api/fn/deadlines/skip-deadline';
import { DeadlineResponse } from '../../api/models/deadline-response';
import { SessionStore } from '../../core/session.store';
import { deferred, Deferred, FakeApi, settle } from '../../testing/fake-api';
import { daysLeftLabel, daysLeftPill, KIND_LABEL, KINDS, overdueCount, RECURRENCE_LABEL, RECURRENCES } from './levels';
import { LevelsPage } from './levels.page';

const BUSINESS = { id: 'b', kind: 'Business', name: 'Acme LLC', playerLabel: 'P1' };
const PERSONAL = { id: 'p', kind: 'Personal', name: 'Personal', playerLabel: 'P2' };

function deadline(entityId: string, id: string, title: string, over: Partial<DeadlineResponse> = {}): DeadlineResponse {
  return {
    id,
    entityId,
    title,
    kind: 'Filing',
    dueDate: '2027-04-15',
    notes: null,
    recurrence: 'None',
    status: 'Open',
    completedOn: null,
    daysLeft: 10,
    sourceModule: null,
    sourceId: null,
    previousId: null,
    ...over,
  };
}

describe('levels helpers (#31)', () => {
  it('labels every kind and recurrence', () => {
    for (const k of KINDS) expect(KIND_LABEL[k]).toBeTruthy();
    for (const r of RECURRENCES) expect(RECURRENCE_LABEL[r]).toBeTruthy();
    expect(KIND_LABEL.ClientRequirement).toBe('Client requirement');
    expect(RECURRENCE_LABEL.None).toBe('Once');
  });

  it('says how many days are left or overdue', () => {
    expect(daysLeftLabel(0)).toBe('Due today');
    expect(daysLeftLabel(1)).toBe('1 day left');
    expect(daysLeftLabel(12)).toBe('12 days left');
    expect(daysLeftLabel(-1)).toBe('1 day overdue');
    expect(daysLeftLabel(-5)).toBe('5 days overdue');
    expect(daysLeftLabel(null)).toBe('');
  });

  it('marks overdue as critical and the next week as a warning', () => {
    expect(daysLeftPill(-1)).toBe('pill-crit');
    expect(daysLeftPill(0)).toBe('pill-warn');
    expect(daysLeftPill(7)).toBe('pill-warn');
    expect(daysLeftPill(8)).toBe('pill-idle');
    expect(daysLeftPill(null)).toBe('pill-idle');
    expect(overdueCount([{ daysLeft: -3 }, { daysLeft: 0 }, { daysLeft: null }, { daysLeft: -1 }])).toBe(2);
  });
});

describe('LevelsPage', () => {
  let api: FakeApi;
  let lists: Map<string, Deferred<DeadlineResponse[]>[]>;
  let session: SessionStore;

  beforeEach(async () => {
    localStorage.clear();
    lists = new Map();
    api = new FakeApi().on(listDeadlines, (p) => {
      const key = `${p.entityId}|${p.status}`;
      const d = deferred<DeadlineResponse[]>();
      lists.set(key, [...(lists.get(key) ?? []), d]);
      return d.promise;
    });
    await TestBed.configureTestingModule({
      imports: [LevelsPage],
      providers: [{ provide: Api, useValue: api }],
    }).compileComponents();
    session = TestBed.inject(SessionStore);
    session.me.set({ displayName: 'Owner', tenantId: 't', entities: [BUSINESS, PERSONAL] });
    session.selectPlayer(BUSINESS.id);
  });

  async function render() {
    const fixture = TestBed.createComponent(LevelsPage);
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

  const titles = (el: HTMLElement) => Array.from(el.querySelectorAll('[data-testid="deadline-title"]')).map((t) => t.textContent?.trim());
  const latest = (key: string) => lists.get(key)!.at(-1)!;
  const button = (el: HTMLElement, name: string) =>
    Array.from(el.querySelectorAll('button')).find((b) => (b.getAttribute('aria-label') ?? b.textContent?.trim()) === name) as HTMLButtonElement;

  it('lists the open deadlines with days left and recurrence, and keeps the newest player when an older answer comes late', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    const region = el.querySelector('section[aria-label="Deadlines"]')!;
    expect(region.getAttribute('aria-busy')).toBe('true');
    expect(api.calls[0].params).toEqual({ entityId: 'b', status: 'Open' });

    session.selectPlayer(PERSONAL.id);
    fixture.detectChanges();
    await settle();
    latest('p|Open').resolve([
      deadline('p', 'd1', 'Renew passport', { daysLeft: -2, kind: 'Renewal' }),
      deadline('p', 'd2', 'Estimated tax', { daysLeft: 5, recurrence: 'Quarterly' }),
    ]);
    await settle();
    // The business list answers after the player changed: it is dropped.
    lists.get('b|Open')![0].resolve([deadline('b', 'd9', 'Acme annual report')]);
    await update(fixture);

    expect(titles(el)).toEqual(['Renew passport', 'Estimated tax']);
    expect(region.getAttribute('aria-busy')).toBe('false');
    const days = Array.from(el.querySelectorAll('[data-testid="days-left"]'));
    expect(days.map((d) => d.textContent?.trim())).toEqual(['2 days overdue', '5 days left']);
    expect(days[0].classList).toContain('pill-crit');
    expect(Array.from(el.querySelectorAll('[data-testid="recurrence"]')).map((r) => r.textContent?.trim())).toEqual(['Once', 'Quarterly']);
    expect(el.querySelector('[data-testid="overdue-count"]')?.textContent?.trim()).toBe('1');
    expect(el.querySelector('[data-testid="deadline-count"]')?.textContent?.trim()).toBe('2');
  });

  it('clears the old rows while another player or view loads', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b|Open').resolve([deadline('b', 'd1', 'Acme annual report')]);
    await update(fixture);
    expect(titles(el)).toEqual(['Acme annual report']);

    button(el, 'Done').click();
    await update(fixture);
    expect(titles(el)).toEqual([]);
    expect(el.textContent).toContain('Loading…');
    expect(api.calls.at(-1)!.params).toEqual({ entityId: 'b', status: 'Done' });

    latest('b|Done').resolve([deadline('b', 'd0', 'Old filing', { status: 'Done', completedOn: '2026-12-01', daysLeft: null })]);
    await update(fixture);
    expect(titles(el)).toEqual(['Old filing']);
    expect(el.textContent).toContain('Done on');
    expect(button(el, 'Done Old filing')).toBeUndefined();

    session.selectPlayer(PERSONAL.id);
    await update(fixture);
    expect(titles(el)).toEqual([]);
  });

  it('asks before marking done, then shows when the next one is due', async () => {
    const closes: unknown[] = [];
    api.on(completeDeadline, (p) => {
      closes.push(p);
      return {
        deadline: deadline('b', 'd1', 'Sales tax', { status: 'Done', completedOn: '2027-01-31', daysLeft: null }),
        next: deadline('b', 'd2', 'Sales tax', { dueDate: '2027-02-28', recurrence: 'Monthly' }),
      };
    });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b|Open').resolve([deadline('b', 'd1', 'Sales tax', { dueDate: '2027-01-31', recurrence: 'Monthly' })]);
    await update(fixture);

    button(el, 'Done Sales tax').click();
    fixture.detectChanges();
    expect(closes).toEqual([]);
    expect(el.textContent).toContain('Mark it done?');

    button(el, 'Yes, done').click();
    await update(fixture);
    expect(closes).toEqual([{ id: 'd1', entityId: 'b' }]);
    expect(el.querySelector('[data-testid="levels-notice"]')?.textContent).toContain('Next one due Feb 28, 2027');
    expect(lists.get('b|Open')!.length).toBe(2);
  });

  it('skip and delete can be called off', async () => {
    const skips: unknown[] = [];
    const deletes: unknown[] = [];
    api.on(skipDeadline, (p) => skips.push(p)).on(deleteDeadline, (p) => deletes.push(p));
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b|Open').resolve([deadline('b', 'd1', 'Send COI')]);
    await update(fixture);

    button(el, 'Skip Send COI').click();
    fixture.detectChanges();
    button(el, 'No').click();
    fixture.detectChanges();
    expect(skips).toEqual([]);

    button(el, 'Delete Send COI').click();
    fixture.detectChanges();
    expect(el.textContent).toContain('Delete it?');
    button(el, 'Yes, delete').click();
    await update(fixture);
    expect(deletes).toEqual([{ id: 'd1', entityId: 'b' }]);
  });

  it('adds a deadline for the selected player and checks the title first', async () => {
    const creates: any[] = [];
    api.on(createDeadline, (p) => {
      creates.push(p);
      return deadline('b', 'd5', p.body.title);
    });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b|Open').resolve([]);
    await update(fixture);

    button(el, '+ NEW LEVEL').click();
    fixture.detectChanges();
    const form = el.querySelector('form')!;
    form.querySelector<HTMLButtonElement>('button[type="submit"]')!.click();
    fixture.detectChanges();
    expect(creates).toEqual([]);
    expect(form.textContent).toContain('Fill in the title');

    const set = (selector: string, value: string) => {
      const input = form.querySelector<HTMLInputElement | HTMLSelectElement>(selector)!;
      input.value = value;
      input.dispatchEvent(new Event(input.tagName === 'SELECT' ? 'change' : 'input'));
    };
    set('input[formcontrolname="title"]', '  Annual report  ');
    set('select[formcontrolname="kind"]', 'Filing');
    set('input[formcontrolname="dueDate"]', '2027-05-01');
    set('select[formcontrolname="recurrence"]', 'Yearly');
    form.querySelector<HTMLButtonElement>('button[type="submit"]')!.click();
    await update(fixture);

    expect(creates).toEqual([
      { entityId: 'b', body: { title: 'Annual report', kind: 'Filing', dueDate: '2027-05-01', recurrence: 'Yearly', notes: null } },
    ]);
    expect(el.querySelector('form')).toBeNull();
  });

  it('closes an open form when the player changes, but not when the view changes', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b|Open').resolve([]);
    await update(fixture);

    button(el, '+ NEW LEVEL').click();
    fixture.detectChanges();
    expect(el.querySelector('form')).not.toBeNull();

    button(el, 'Done').click();
    await update(fixture);
    expect(el.querySelector('form')).not.toBeNull();

    session.selectPlayer(PERSONAL.id);
    await update(fixture);
    expect(el.querySelector('form')).toBeNull();
  });
});
