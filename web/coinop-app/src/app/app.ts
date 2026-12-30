import { Component, OnInit, inject } from '@angular/core';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { NAV, navTag } from './core/nav';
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
  protected readonly navTag = navTag;

  ngOnInit(): void {
    void this.session.load();
  }
}
