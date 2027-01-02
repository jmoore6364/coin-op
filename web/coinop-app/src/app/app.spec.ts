import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { App } from './app';
import { NAV, navTag } from './core/nav';
import { SessionStore } from './core/session.store';

describe('App shell', () => {
  beforeEach(async () => {
    localStorage.clear();
    await TestBed.configureTestingModule({
      imports: [App],
      providers: [provideHttpClient(), provideHttpClientTesting(), provideRouter([])],
    }).compileComponents();
  });

  it('shows the Coin-Op brand', async () => {
    const fixture = TestBed.createComponent(App);
    await fixture.whenStable();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('h1')?.textContent).toContain('COIN-OP');
  });

  it('uses arcade names by default and plain names when arcade mode is off', async () => {
    const fixture = TestBed.createComponent(App);
    const session = TestBed.inject(SessionStore);
    fixture.detectChanges();
    const nav = () => (fixture.nativeElement as HTMLElement).querySelector('nav')!.textContent!;

    expect(nav()).toContain('Levels');
    session.arcadeMode.set(false);
    fixture.detectChanges();
    expect(nav()).toContain('Deadlines');
    expect(nav()).not.toContain('Levels');
  });

  it('tags only the areas not built yet, with "soon" instead of a phase number', async () => {
    const fixture = TestBed.createComponent(App);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    const links = Array.from(el.querySelectorAll<HTMLAnchorElement>('nav a[href]'));
    const tagOf = (path: string) =>
      links.find((a) => a.getAttribute('href') === '/' + path)?.querySelector('[data-testid="nav-tag"]')?.textContent?.trim() ?? null;

    for (const built of ['home', 'levels', 'worlds', 'inventory', 'review', 'coins', 'receipts', 'lives', 'payroll']) expect(tagOf(built), built).toBeNull();
    expect(navTag({ ...NAV[0], built: false })).toBe('soon');
    expect(el.querySelector('nav')!.textContent).not.toMatch(/\bP[123]\b/);
  });

  it('switches to plain names from the arcade mode toggle and saves the choice', async () => {
    const fixture = TestBed.createComponent(App);
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    const http = TestBed.inject(HttpTestingController);
    const toggle = el.querySelector<HTMLInputElement>('[data-testid="arcade-toggle"]')!;
    expect(toggle.checked).toBe(true);

    toggle.click();
    fixture.detectChanges();
    const nav = el.querySelector('nav')!.textContent!;
    expect(nav).toContain('Subscriptions');
    expect(nav).toContain('Documents');
    expect(nav).toContain('Settings');
    expect(nav).not.toContain('Lives');
    expect(nav).not.toContain('Options');
    const save = http.expectOne((r) => r.method === 'PUT' && r.url.endsWith('/api/me/preferences'));
    expect(save.request.body).toEqual({ arcadeMode: false });
  });
});
