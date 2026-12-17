import { Component, OnInit, inject } from '@angular/core';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { NAV } from './core/nav';
import { SessionStore } from './core/session.store';
import { PlayerSelect } from './layout/player-select';

@Component({
  selector: 'app-root',
  imports: [RouterOutlet, RouterLink, RouterLinkActive, PlayerSelect],
  templateUrl: './app.html',
})
export class App implements OnInit {
  protected readonly session = inject(SessionStore);
  protected readonly nav = NAV;

  ngOnInit(): void {
    void this.session.load();
  }
}
