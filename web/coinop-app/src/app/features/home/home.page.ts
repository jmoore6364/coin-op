import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { Api } from '../../api/api';
import { listModules } from '../../api/fn/coin-op/list-modules';
import { listIntakeResults } from '../../api/fn/documents/list-intake-results';
import { pingIntake } from '../../api/fn/documents/ping-intake';
import { IntakeResultResponse } from '../../api/models/intake-result-response';
import { ModuleInfo } from '../../api/models/module-info';
import { SessionStore } from '../../core/session.store';

@Component({
  selector: 'co-home-page',
  imports: [DatePipe],
  templateUrl: './home.page.html',
})
export class HomePage implements OnInit {
  private readonly api = inject(Api);
  protected readonly session = inject(SessionStore);

  protected readonly modules = signal<ModuleInfo[]>([]);
  protected readonly results = signal<IntakeResultResponse[]>([]);
  protected readonly pinging = signal(false);
  protected readonly pingError = signal<string | null>(null);
  protected readonly today = new Date();

  protected readonly greeting = computed(() => {
    const name = this.session.me()?.displayName ?? 'Player';
    return this.session.arcadeMode() ? `READY, ${name.toUpperCase()}` : `Welcome, ${name}`;
  });

  async ngOnInit(): Promise<void> {
    try {
      this.modules.set(await this.api.invoke(listModules));
      await this.refreshResults();
    } catch {
      // The shell shows the offline banner.
    }
  }

  /** Sends a test file through RabbitMQ to the extracted intake worker and waits for the reply. */
  async pingIntake(): Promise<void> {
    const entity = this.session.activeEntity();
    if (!entity) return;

    this.pinging.set(true);
    this.pingError.set(null);
    try {
      const { requestId } = await this.api.invoke(pingIntake, { entityId: entity.id });
      for (let attempt = 0; attempt < 20; attempt++) {
        await new Promise((r) => setTimeout(r, 500));
        await this.refreshResults();
        if (this.results().some((r) => r.id === requestId)) return;
      }
      this.pingError.set('No reply from the intake worker after 10 seconds. Is it running in the Aspire dashboard?');
    } catch {
      this.pingError.set('The API rejected the request.');
    } finally {
      this.pinging.set(false);
    }
  }

  private async refreshResults(): Promise<void> {
    this.results.set(await this.api.invoke(listIntakeResults));
  }
}
