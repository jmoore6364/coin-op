import { TestBed } from '@angular/core/testing';
import { Api } from '../api/api';
import { getMe } from '../api/fn/coin-op/get-me';
import { getPreferences } from '../api/fn/coin-op/get-preferences';
import { updatePreferences } from '../api/fn/coin-op/update-preferences';
import { deferred, FakeApi, settle } from '../testing/fake-api';
import { pickLabel, TERMS } from './labels';
import { NAV } from './nav';
import { SessionStore } from './session.store';

describe('arcade labels', () => {
  it('picks the arcade or the plain name', () => {
    expect(pickLabel({ arcade: 'Lives', plain: 'Subscriptions' }, true)).toBe('Lives');
    expect(pickLabel({ arcade: 'Lives', plain: 'Subscriptions' }, false)).toBe('Subscriptions');
  });

  it('has a plain name for every arcade word', () => {
    for (const label of [...NAV, ...Object.values(TERMS)]) {
      expect(label.plain.trim()).not.toBe('');
      expect(label.arcade.trim()).not.toBe('');
    }
    // Every area but Payroll has an arcade name of its own.
    expect(NAV.filter((n) => n.plain === n.arcade).map((n) => n.path)).toEqual(['payroll']);
  });
});

describe('SessionStore arcade mode (#35)', () => {
  let api: FakeApi;
  let session: SessionStore;

  function setUp(configure: (api: FakeApi) => void = () => undefined) {
    localStorage.clear();
    api = new FakeApi().on(getMe, () => ({ tenantId: 't', displayName: 'Owner', entities: [] }));
    configure(api);
    TestBed.configureTestingModule({ providers: [{ provide: Api, useValue: api }] });
    session = TestBed.inject(SessionStore);
  }

  it('switches every label between arcade and plain names', () => {
    setUp();
    expect(session.arcadeMode()).toBe(true);
    expect(session.label(NAV.find((n) => n.path === 'lives')!)).toBe('Lives');
    expect(session.term('player')).toBe('player');
    expect(session.term('settings')).toBe('Options');

    session.arcadeMode.set(false);
    expect(session.label(NAV.find((n) => n.path === 'lives')!)).toBe('Subscriptions');
    expect(session.label(NAV.find((n) => n.path === 'inventory')!)).toBe('Documents');
    expect(session.label(NAV.find((n) => n.path === 'levels')!)).toBe('Deadlines');
    expect(session.term('player')).toBe('entity');
    expect(session.term('settings')).toBe('Settings');
    expect(session.term('powerUps')).toBe('Pinned documents');
  });

  it('takes the choice saved on the server when it loads', async () => {
    setUp((a) => a.on(getPreferences, () => ({ arcadeMode: false })));
    await session.load();
    await settle();
    expect(session.arcadeMode()).toBe(false);
  });

  it('saves a change on the server', async () => {
    setUp((a) => a.on(updatePreferences, (p) => ({ arcadeMode: p.body.arcadeMode })));
    await session.setArcadeMode(false);
    expect(session.arcadeMode()).toBe(false);
    expect(api.calls.find((c) => c.fn === updatePreferences)?.params).toEqual({ body: { arcadeMode: false } });
    expect(session.preferenceError()).toBeNull();
  });

  it('keeps a change made while the saved choice was on its way', async () => {
    const saved = deferred<{ arcadeMode: boolean }>();
    setUp((a) => a.on(getPreferences, () => saved.promise).on(updatePreferences, (p) => ({ arcadeMode: p.body.arcadeMode })));
    void session.load();
    await session.setArcadeMode(false);
    saved.resolve({ arcadeMode: true });
    await settle();
    expect(session.arcadeMode()).toBe(false);
  });

  it('says when a change could not be saved, and keeps it until reload', async () => {
    setUp((a) => a.on(updatePreferences, () => Promise.reject(new Error('offline'))));
    await session.setArcadeMode(false);
    expect(session.arcadeMode()).toBe(false);
    expect(session.preferenceError()).toContain('Could not save');
  });
});
