import { TestBed } from '@angular/core/testing';
import { Api } from '../../api/api';
import { checkDeadlineSources } from '../../api/fn/deadlines/check-deadline-sources';
import { completeDeadline } from '../../api/fn/deadlines/complete-deadline';
import { createDeadline } from '../../api/fn/deadlines/create-deadline';
import { deleteDeadline } from '../../api/fn/deadlines/delete-deadline';
import { getLevelsSummary } from '../../api/fn/deadlines/get-levels-summary';
import { listDeadlines } from '../../api/fn/deadlines/list-deadlines';
import { markBossDeadline } from '../../api/fn/deadlines/mark-boss-deadline';
import { unmarkBossDeadline } from '../../api/fn/deadlines/unmark-boss-deadline';
import { skipDeadline } from '../../api/fn/deadlines/skip-deadline';
import { DeadlineResponse } from '../../api/models/deadline-response';
import { LevelsSummaryResponse } from '../../api/models/levels-summary-response';
import { SessionStore } from '../../core/session.store';
import { deferred, Deferred, FakeApi, settle } from '../../testing/fake-api';
import {
  countdown,
  daysLeftLabel,
  daysLeftPill,
  KIND_LABEL,
  KINDS,
  overdueCount,
  RECURRENCE_LABEL,
  RECURRENCES,
  reminderLabel,
  reminderPill,
  sourceCheckNotice,
  sourceLabel,
  sourcesLabel,
} from './levels';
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
    reminder: null,
    isBoss: false,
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

describe('levels helpers (#32)', () => {
  it('labels the reminder windows: 14 days quiet, 3 days critical', () => {
    expect(reminderLabel(14)).toBe('14-day reminder');
    expect(reminderLabel(3)).toBe('3-day reminder');
    expect(reminderLabel(null)).toBe('');
    expect(reminderPill(14)).toBe('pill-idle');
    expect(reminderPill(3)).toBe('pill-crit');
  });

  it('counts down to the end of the due day in days, and hours under 2 days', () => {
    // Due Apr 15: it runs out at midnight after it.
    expect(countdown('2027-04-15', new Date(2027, 3, 1, 12, 0)).label).toBe('14 days');
    expect(countdown('2027-04-15', new Date(2027, 3, 14, 0, 0))).toEqual({ running: true, days: 2, hours: 0, label: '2 days' });
    expect(countdown('2027-04-15', new Date(2027, 3, 14, 0, 1)).label).toBe('1 day 23 hours');
    expect(countdown('2027-04-15', new Date(2027, 3, 14, 23, 0)).label).toBe('1 day 1 hour');
    expect(countdown('2027-04-15', new Date(2027, 3, 15, 18, 30)).label).toBe('5 hours');
    expect(countdown('2027-04-15', new Date(2027, 3, 15, 23, 30)).label).toBe('under 1 hour');
    expect(countdown('2027-04-15', new Date(2027, 3, 16, 0, 0))).toEqual({ running: false, days: 0, hours: 0, label: 'Overdue' });
  });
});

describe('levels helpers (#33)', () => {
  it('names the module a deadline came from, in arcade and plain words', () => {
    expect(sourceLabel('Documents', true)).toBe('from Inventory');
    expect(sourceLabel('Documents', false)).toBe('from Documents');
    expect(sourceLabel('Subscriptions', true)).toBe('from Lives');
    expect(sourceLabel('Subscriptions', false)).toBe('from Subscriptions');
    expect(sourceLabel('Clients', true)).toBe('from Worlds');
    expect(sourceLabel('Clients', false)).toBe('from Clients');
    expect(sourceLabel('Payroll', true)).toBe('from Payroll');
    expect(sourceLabel(null, true)).toBe('');
    expect(sourcesLabel(true)).toBe('Inventory, Lives and Worlds');
    expect(sourcesLabel(false)).toBe('Documents, Subscriptions and Clients');
  });

  it('says what a check found, for this player and the others', () => {
    expect(sourceCheckNotice(0, 0, true)).toBe('Nothing new from Inventory, Lives and Worlds.');
    expect(sourceCheckNotice(1, 0, true)).toBe('Added 1 level from Inventory, Lives and Worlds.');
    expect(sourceCheckNotice(2, 1, false)).toBe('Added 2 deadlines from Documents, Subscriptions and Clients, and 1 for another entity.');
    expect(sourceCheckNotice(0, 3, true)).toBe('Nothing new for this player from Inventory, Lives and Worlds; added 3 for other players.');
  });
});

describe('LevelsPage', () => {
  let api: FakeApi;
  let lists: Map<string, Deferred<DeadlineResponse[]>[]>;
  let summaries: Map<string, Deferred<LevelsSummaryResponse>[]>;
  let session: SessionStore;

  beforeEach(async () => {
    localStorage.clear();
    lists = new Map();
    summaries = new Map();
    api = new FakeApi()
      .on(listDeadlines, (p) => {
        const key = `${p.entityId}|${p.status}`;
        const d = deferred<DeadlineResponse[]>();
        lists.set(key, [...(lists.get(key) ?? []), d]);
        return d.promise;
      })
      .on(getLevelsSummary, (p) => {
        const d = deferred<LevelsSummaryResponse>();
        summaries.set(p.entityId, [...(summaries.get(p.entityId) ?? []), d]);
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
    expect(api.calls[1].params).toEqual({ entityId: 'b' });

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
    // The streak and the Boss belong to the player, not the view: not loaded again.
    expect(summaries.get('b')!.length).toBe(1);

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

  const testid = (el: HTMLElement, id: string) => el.querySelector(`[data-testid="${id}"]`)?.textContent?.trim();

  it('shows the reminder badges, the streak and the default Boss with its countdown, for the newest player only', async () => {
    const now = new Date();
    const iso = (days: number) => {
      const d = new Date(now.getFullYear(), now.getMonth(), now.getDate() + days);
      return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
    };
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    expect(testid(el, 'streak')).toBe('…');
    expect(el.querySelector('[data-testid="boss-card"]')!.getAttribute('aria-busy')).toBe('true');

    session.selectPlayer(PERSONAL.id);
    await update(fixture);
    const tax = deadline('p', 'p1', 'Estimated tax', { dueDate: iso(10), daysLeft: 10, reminder: 14 });
    const tags = deadline('p', 'p2', 'Car tags', { kind: 'Renewal', dueDate: iso(2), daysLeft: 2, reminder: 3 });
    latest('p|Open').resolve([tags, tax]);
    summaries.get('p')![0].resolve({ streak: 4, boss: { deadline: tax, marked: false, year: 2027 } });
    // The business answers late: dropped.
    summaries.get('b')![0].resolve({ streak: 9, boss: null });
    await update(fixture);

    const reminders = Array.from(el.querySelectorAll('[data-testid="reminder"]'));
    expect(reminders.map((r) => r.textContent?.trim())).toEqual(['3-day reminder', '14-day reminder']);
    expect(reminders[0].classList).toContain('pill-crit');
    expect(reminders[1].classList).toContain('pill-idle');
    expect(testid(el, 'streak')).toBe('4');
    expect(el.textContent).toContain('Streak');
    expect(testid(el, 'boss-title')).toBe('Estimated tax');
    expect(testid(el, 'boss-source')).toBe('the next filing, until you choose one');
    expect(testid(el, 'boss-countdown')).toMatch(/^1[01] days$/);
    expect(el.querySelectorAll('[data-testid="boss-pill"]').length).toBe(1);
    expect(el.querySelector('[data-testid="boss-card"]')!.textContent).toContain('Boss level of 2027');

    // Plain labels.
    session.arcadeMode.set(false);
    fixture.detectChanges();
    expect(el.textContent).toContain('On-time streak');
    expect(el.querySelector('[data-testid="boss-card"]')!.textContent).toContain('Biggest deadline of 2027');
  });

  it('a Boss under 2 days counts hours, and a beaten one says when', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    // Due tomorrow: the end of that day is always 24 to 48 hours away, whatever the time now (now + 30 hours was over 48
    // after 6 pm).
    const soon = new Date();
    soon.setDate(soon.getDate() + 1);
    const iso = `${soon.getFullYear()}-${String(soon.getMonth() + 1).padStart(2, '0')}-${String(soon.getDate()).padStart(2, '0')}`;
    latest('b|Open').resolve([]);
    summaries.get('b')![0].resolve({ streak: 0, boss: { deadline: deadline('b', 'd1', 'Annual report', { dueDate: iso }), marked: true, year: 2027 } });
    await update(fixture);
    expect(testid(el, 'boss-countdown')).toMatch(/hour/);
    expect(testid(el, 'boss-source')).toBe('chosen by you');
    expect(testid(el, 'streak')).toBe('0');

    const done = deadline('b', 'd1', 'Annual report', { status: 'Done', completedOn: '2027-03-01', daysLeft: null, isBoss: true });
    session.selectPlayer(PERSONAL.id);
    await update(fixture);
    // Another player's Boss never stays up while the new one loads.
    expect(testid(el, 'boss-title')).toBeUndefined();
    summaries.get('p')![0].resolve({ streak: 1, boss: { deadline: { ...done, entityId: 'p' }, marked: true, year: 2027 } });
    await update(fixture);
    expect(testid(el, 'boss-countdown')).toBe('Beaten Mar 1, 2027');
  });

  it('marks a deadline as the Boss and unmarks it from the card, reloading the list and the summary', async () => {
    const marks: unknown[] = [];
    const unmarks: unknown[] = [];
    api
      .on(markBossDeadline, (p) => {
        marks.push(p);
        return deadline('b', 'd2', 'Annual report', { isBoss: true });
      })
      .on(unmarkBossDeadline, (p) => {
        unmarks.push(p);
        return deadline('b', 'd2', 'Annual report');
      });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    const report = deadline('b', 'd2', 'Annual report');
    latest('b|Open').resolve([deadline('b', 'd1', 'Sales tax'), report]);
    summaries.get('b')![0].resolve({ streak: 2, boss: { deadline: deadline('b', 'd1', 'Sales tax'), marked: false, year: 2027 } });
    await update(fixture);
    expect(button(el, 'Unmark Sales tax')).toBeUndefined();

    button(el, 'Make Annual report the Boss').click();
    await update(fixture);
    expect(marks).toEqual([{ id: 'd2', entityId: 'b' }]);
    expect(testid(el, 'levels-notice')).toBe('Annual report is the Boss level now.');
    expect(lists.get('b|Open')!.length).toBe(2);
    expect(summaries.get('b')!.length).toBe(2);

    const marked = deadline('b', 'd2', 'Annual report', { isBoss: true });
    latest('b|Open').resolve([deadline('b', 'd1', 'Sales tax'), marked]);
    summaries.get('b')![1].resolve({ streak: 2, boss: { deadline: marked, marked: true, year: 2027 } });
    await update(fixture);
    expect(testid(el, 'boss-title')).toBe('Annual report');
    // Already the Boss: no button to mark it again.
    expect(button(el, 'Make Annual report the Boss')).toBeUndefined();

    button(el, 'Unmark Annual report').click();
    await update(fixture);
    expect(unmarks).toEqual([{ id: 'd2', entityId: 'b' }]);
    expect(summaries.get('b')!.length).toBe(3);
  });

  it('labels deadlines made from Inventory, Lives and Worlds', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b|Open').resolve([
      deadline('b', 'd1', 'Renew Sample COI', { kind: 'Renewal', sourceModule: 'Documents', sourceId: 'x1' }),
      deadline('b', 'd2', 'Sample Hosting renews', { kind: 'Renewal', sourceModule: 'Subscriptions', sourceId: 'x2' }),
      deadline('b', 'd3', 'Annual report'),
      deadline('b', 'd4', 'Certificate of insurance for Sample Client', { kind: 'ClientRequirement', sourceModule: 'Clients', sourceId: 'x4' }),
    ]);
    await update(fixture);
    const pills = () => Array.from(el.querySelectorAll('[data-testid="deadline-source"]')).map((p) => p.textContent?.trim());
    expect(pills()).toEqual(['from Inventory', 'from Lives', 'from Worlds']);

    session.arcadeMode.set(false);
    fixture.detectChanges();
    expect(pills()).toEqual(['from Documents', 'from Subscriptions', 'from Clients']);
  });

  it('checks Inventory, Lives and Worlds now, says what it added and reloads the list and the summary', async () => {
    const checks: unknown[] = [];
    let answer = deferred<unknown>();
    api.on(checkDeadlineSources, (p) => {
      checks.push(p);
      return answer.promise;
    });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b|Open').resolve([]);
    summaries.get('b')![0].resolve({ streak: 0, boss: null });
    await update(fixture);

    const check = button(el, 'Check Inventory, Lives and Worlds now');
    check.click();
    await update(fixture);
    expect(checks).toEqual([{ entityId: 'b' }]);
    expect(check.disabled).toBe(true);
    expect(check.textContent?.trim()).toBe('CHECKING…');

    answer.resolve({ added: [deadline('b', 'd1', 'Renew Sample COI', { sourceModule: 'Documents' })], addedForOtherPlayers: 1 });
    await update(fixture);
    expect(testid(el, 'levels-notice')).toBe('Added 1 level from Inventory, Lives and Worlds, and 1 for another player.');
    expect(lists.get('b|Open')!.length).toBe(2);
    expect(summaries.get('b')!.length).toBe(2);
    latest('b|Open').resolve([deadline('b', 'd1', 'Renew Sample COI', { sourceModule: 'Documents' })]);
    await update(fixture);
    expect(titles(el)).toEqual(['Renew Sample COI']);
    expect(check.disabled).toBe(false);

    // The notice rewords itself when arcade mode is switched while it is shown.
    session.arcadeMode.set(false);
    await update(fixture);
    expect(testid(el, 'levels-notice')).toBe('Added 1 deadline from Documents, Subscriptions and Clients, and 1 for another entity.');
    session.arcadeMode.set(true);
    await update(fixture);

    // An answer for a player no longer selected is dropped.
    answer = deferred<unknown>();
    check.click();
    await update(fixture);
    session.selectPlayer(PERSONAL.id);
    await update(fixture);
    answer.resolve({ added: [], addedForOtherPlayers: 2 });
    await update(fixture);
    expect(testid(el, 'levels-notice')).toBe('');
    expect(lists.get('b|Open')!.length).toBe(2);
  });

  it('says so when the check fails', async () => {
    api.on(checkDeadlineSources, () => Promise.reject(new Error('down')));
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    session.arcadeMode.set(false);
    await update(fixture);
    button(el, 'Check Documents, Subscriptions and Clients now').click();
    await update(fixture);
    expect(el.querySelector('[role="alert"]')?.textContent).toContain('Could not check Documents, Subscriptions and Clients.');
  });
});
