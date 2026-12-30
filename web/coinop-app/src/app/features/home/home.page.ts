import { Component, OnInit, computed, effect, inject, signal, untracked } from '@angular/core';
import { DatePipe } from '@angular/common';
import { RouterLink } from '@angular/router';
import { Api } from '../../api/api';
import { getMonthSummary } from '../../api/fn/ledger/get-month-summary';
import { listTransactionMonths } from '../../api/fn/ledger/list-transaction-months';
import { getLivesAtRisk } from '../../api/fn/subscriptions/get-lives-at-risk';
import { LivesAtRiskResponse } from '../../api/models/lives-at-risk-response';
import { MonthSummaryResponse } from '../../api/models/month-summary-response';
import { listModules } from '../../api/fn/coin-op/list-modules';
import { listIntakeResults } from '../../api/fn/documents/list-intake-results';
import { pingIntake } from '../../api/fn/documents/ping-intake';
import { IntakeResultResponse } from '../../api/models/intake-result-response';
import { ModuleInfo } from '../../api/models/module-info';
import { LatestRequest } from '../../core/latest';
import { SessionStore } from '../../core/session.store';
import { monthLabel } from '../coins/transactions';
import { formatCents, formatDay } from '../lives/money';
import { monthOptions, renewsLabel, thisMonth } from './home';
import { NeedsYouPanel } from './needs-you.panel';

@Component({
  selector: 'co-home-page',
  imports: [DatePipe, RouterLink, NeedsYouPanel],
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

  protected readonly formatCents = formatCents;
  protected readonly formatDay = formatDay;
  protected readonly monthLabel = monthLabel;
  protected readonly renewsLabel = renewsLabel;

  // The selected player's month and lives at risk. Never a figure across players.
  protected readonly month = signal(thisMonth());
  protected readonly months = signal<string[]>([thisMonth()]);
  protected readonly summary = signal<MonthSummaryResponse | null>(null);
  protected readonly atRisk = signal<LivesAtRiskResponse | null>(null);
  private readonly loadingPlayerData = signal(false);
  private readonly loadingMonth = signal(false);
  protected readonly loadingPlayer = computed(() => this.loadingPlayerData() || this.loadingMonth());
  /** True when the selected player's month could not be loaded; worded in the template so it follows arcade mode. */
  protected readonly playerError = signal(false);
  /** Drop answers for a player or month that is no longer selected. */
  private readonly playerLoad = new LatestRequest();
  private readonly summaryLoad = new LatestRequest();

  constructor() {
    effect(() => {
      const entity = this.session.activeEntity();
      untracked(() => {
        this.summary.set(null);
        this.atRisk.set(null);
        this.month.set(thisMonth());
        this.months.set([thisMonth()]);
        if (entity) void this.loadPlayer(entity.id);
      });
    });
  }

  protected readonly greeting = computed(() => {
    const name = this.session.me()?.displayName ?? (this.session.arcadeMode() ? 'Player' : 'there');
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

  private async loadPlayer(entityId: string): Promise<void> {
    const isCurrent = this.playerLoad.start();
    this.loadingPlayerData.set(true);
    this.playerError.set(false);
    const summary = this.loadSummary(entityId, this.month());
    try {
      const [months, atRisk] = await Promise.all([
        this.api.invoke(listTransactionMonths, { entityId }),
        this.api.invoke(getLivesAtRisk, { entityId }),
      ]);
      if (!isCurrent()) return;
      this.months.set(monthOptions(thisMonth(), months));
      this.atRisk.set(atRisk);
    } catch {
      if (isCurrent()) this.playerError.set(true);
    } finally {
      if (isCurrent()) this.loadingPlayerData.set(false);
    }
    await summary;
  }

  /** One player's month. A later player or month pick drops this answer. */
  private async loadSummary(entityId: string, month: string): Promise<void> {
    const isCurrent = this.summaryLoad.start();
    this.loadingMonth.set(true);
    try {
      const summary = await this.api.invoke(getMonthSummary, { entityId, month });
      if (isCurrent()) this.summary.set(summary);
    } catch {
      if (isCurrent()) this.playerError.set(true);
    } finally {
      if (isCurrent()) this.loadingMonth.set(false);
    }
  }

  protected async selectMonth(month: string): Promise<void> {
    const entity = this.session.activeEntity();
    if (!entity || !month) return;
    this.month.set(month);
    // The old month's figures go, so they are never shown under the new month's name.
    this.summary.set(null);
    this.playerError.set(false);
    await this.loadSummary(entity.id, month);
  }

  private async refreshResults(): Promise<void> {
    this.results.set(await this.api.invoke(listIntakeResults));
  }
}
