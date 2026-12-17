import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { App } from './app';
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
});
