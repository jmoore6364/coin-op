/**
 * Home (#34): "Needs you this week". What needs the owner in the next 7 days or is overdue, across every player, each item
 * labelled with its player. Built in the browser from each module's own endpoints, so no module reads another's data.
 * An item may show its own amount; there is never a figure added up across items or players.
 */

import type { AtRiskLife } from '../../api/models/at-risk-life';
import type { ClientProgressResponse } from '../../api/models/client-progress-response';
import type { DeadlineResponse } from '../../api/models/deadline-response';
import type { ReceiptResponse } from '../../api/models/receipt-response';
import type { ReceiptToDoResponse } from '../../api/models/receipt-to-do-response';
import type { RenewalCalendarResponse } from '../../api/models/renewal-calendar-response';
import { reviewCountLabel } from '../review/review';
import type { VaultDocumentResponse } from '../../api/models/vault-document-response';
import { daysLeftLabel } from '../levels/levels';
import { splitCharges } from '../receipts/matching';
import { inReviewQueue } from '../receipts/receipts';
import { daysOverdueLabel, endedAgoWords, endsWords } from '../worlds/progress';

/** Due within this many days (or overdue) counts as this week. */
export const WEEK_DAYS = 7;

/** Where an item comes from: the area it links to. The review queue's count comes from Inventory's list, so it is not asked on its own. */
export type NeedsYouSource = 'levels' | 'inventory' | 'review' | 'lives' | 'receipts' | 'worlds';

/** The areas asked for each player, in the order their failures are noted. */
export const SOURCES: readonly Exclude<NeedsYouSource, 'review'>[] = ['levels', 'inventory', 'lives', 'receipts', 'worlds'];

export interface NeedsYouPlayer {
  id: string;
  name: string;
}

export interface NeedsYouItem {
  /** Unique across the whole list. */
  key: string;
  entityId: string;
  entityName: string;
  source: NeedsYouSource;
  title: string;
  /** "2 days overdue", "expires in 3 days", "drained", "renews tomorrow", "2 to check". */
  status: string;
  pill: string;
  /** Days until it is due (negative when overdue), or null when it has no date (drained, receipts to check). */
  days: number | null;
  boss: boolean;
  /** This item's own amount, if it has one. Never added to anything. */
  amountCents: number | null;
  /** The route to open, with this item's player selected. */
  path: string;
}

/** Due within the week, or overdue. */
export function thisWeek(days: number | null | undefined): days is number {
  return days !== null && days !== undefined && days <= WEEK_DAYS;
}

function duePill(days: number): string {
  return days < 0 ? 'pill-crit' : 'pill-warn';
}

/** Open deadlines (Boss included) due this week or overdue. */
export function fromDeadlines(player: NeedsYouPlayer, deadlines: readonly DeadlineResponse[]): NeedsYouItem[] {
  return deadlines
    .filter((d) => d.status === 'Open' && thisWeek(d.daysLeft))
    .map((d) => ({
      key: `levels:${d.id}`,
      entityId: player.id,
      entityName: player.name,
      source: 'levels' as const,
      title: d.title,
      status: daysLeftLabel(d.daysLeft),
      pill: duePill(d.daysLeft!),
      days: d.daysLeft,
      boss: d.isBoss,
      amountCents: null,
      path: '/levels',
    }));
}

function expiryWords(days: number): string {
  if (days < 0) return 'expired';
  if (days === 0) return 'expires today';
  return days === 1 ? 'expires tomorrow' : `expires in ${days} days`;
}

/** Documents that have expired, or expire this week. */
export function fromDocuments(player: NeedsYouPlayer, documents: readonly VaultDocumentResponse[]): NeedsYouItem[] {
  return documents
    .filter((d) => d.expiry === 'Expired' || (d.expiry === 'Expiring' && thisWeek(d.daysToExpiry)))
    .map((d) => {
      // An expired document with no count still sorts with the overdue ones.
      const days = d.daysToExpiry ?? (d.expiry === 'Expired' ? -1 : 0);
      const expired = d.expiry === 'Expired' || days < 0;
      return {
        key: `inventory:${d.id}`,
        entityId: player.id,
        entityName: player.name,
        source: 'inventory' as const,
        title: d.title,
        status: expired ? 'expired' : expiryWords(days),
        pill: expired ? 'pill-crit' : 'pill-warn',
        days,
        boss: false,
        amountCents: null,
        path: '/inventory',
      };
    });
}

/** The review queue (#50): one item per player for documents read and waiting to be confirmed, if any. */
export function fromDocumentsToReview(player: NeedsYouPlayer, documents: readonly Pick<VaultDocumentResponse, 'intakeStatus'>[]): NeedsYouItem[] {
  const count = documents.filter((d) => d.intakeStatus === 'NeedsReview').length;
  if (count === 0) return [];
  return [
    {
      key: `review:${player.id}`,
      entityId: player.id,
      entityName: player.name,
      source: 'review',
      title: reviewCountLabel(count),
      status: 'waiting for you',
      pill: 'pill-warn',
      days: null,
      boss: false,
      amountCents: null,
      path: '/review',
    },
  ];
}

function renewsWords(days: number): string {
  if (days <= 0) return 'renews today';
  return days === 1 ? 'renews tomorrow' : `renews in ${days} days`;
}

/** Drained lives, and lives that renew this week. */
export function fromLives(player: NeedsYouPlayer, lives: readonly AtRiskLife[], arcade: boolean): NeedsYouItem[] {
  return lives
    .filter((l) => l.drained || thisWeek(l.renewsInDays))
    .map((l) => {
      const renewing = thisWeek(l.renewsInDays);
      const words = [l.drained ? (arcade ? 'drained' : 'unused 60+ days') : '', renewing ? renewsWords(l.renewsInDays!) : '']
        .filter(Boolean)
        .join(', ');
      return {
        key: `lives:${l.id}`,
        entityId: player.id,
        entityName: player.name,
        source: 'lives' as const,
        title: l.vendor,
        status: words,
        pill: l.drained ? 'pill-crit' : 'pill-warn',
        days: renewing ? Math.max(0, l.renewsInDays!) : null,
        boss: false,
        amountCents: l.priceCents,
        path: '/lives',
      };
    });
}

/** One item per player for receipts waiting in the review queue, if any. */
export function fromReceipts(player: NeedsYouPlayer, receipts: readonly ReceiptResponse[]): NeedsYouItem[] {
  const count = receipts.filter(inReviewQueue).length;
  if (count === 0) return [];
  return [
    {
      key: `receipts:${player.id}`,
      entityId: player.id,
      entityName: player.name,
      source: 'receipts',
      title: count === 1 ? '1 receipt to check' : `${count} receipts to check`,
      status: 'waiting for you',
      pill: 'pill-warn',
      days: null,
      boss: false,
      amountCents: null,
      path: '/receipts',
    },
  ];
}

/**
 * One item per player for this month's charges still waiting for a receipt (the ledger's receipt to-do list), if any.
 * Charges marked as needing no receipt don't count. Only a count: no money figure.
 */
export function fromChargesWaiting(player: NeedsYouPlayer, todo: Pick<ReceiptToDoResponse, 'charges'>): NeedsYouItem[] {
  const count = splitCharges(todo.charges).open.length;
  if (count === 0) return [];
  return [
    {
      key: `receipt-charges:${player.id}`,
      entityId: player.id,
      entityName: player.name,
      source: 'receipts',
      title: count === 1 ? '1 charge waiting for a receipt' : `${count} charges waiting for a receipt`,
      status: 'this month',
      pill: 'pill-warn',
      days: null,
      boss: false,
      amountCents: null,
      path: '/receipts',
    },
  ];
}

/**
 * Worlds (#41): each overdue expected payment, named with its client, with what is still to come on it (its own amount;
 * none when it is an hourly payment not estimated yet).
 */
export function fromOverduePayments(player: NeedsYouPlayer, clients: readonly Pick<ClientProgressResponse, 'clientName' | 'overdue'>[]): NeedsYouItem[] {
  return clients.flatMap((c) =>
    c.overdue.map((o) => ({
      key: `worlds:${o.id}`,
      entityId: player.id,
      entityName: player.name,
      source: 'worlds' as const,
      title: `${c.clientName}: ${o.label}`,
      status: daysOverdueLabel(o.daysOverdue),
      pill: 'pill-crit',
      days: -o.daysOverdue,
      boss: false,
      amountCents: o.isEstimate && o.remainingCents === 0 ? null : o.remainingCents,
      path: '/worlds',
    })),
  );
}

/**
 * Worlds (#41): contracts that end in the next 7 days (renew them or let them end), and active contracts already past
 * their end date, however long ago (renew them or end them), from the renewal calendar.
 */
export function fromContractsEnding(player: NeedsYouPlayer, calendar: Pick<RenewalCalendarResponse, 'entries'>): NeedsYouItem[] {
  return calendar.entries
    .filter((e) => (e.kind === 'ContractEnds' && e.daysLeft >= 0 && thisWeek(e.daysLeft)) || e.kind === 'ContractLapsed')
    .map((e) => ({
      key: `worlds-ends:${e.contractId}`,
      entityId: player.id,
      entityName: player.name,
      source: 'worlds' as const,
      title: `${e.clientName}: ${e.contractTitle}`,
      status: e.kind === 'ContractLapsed' ? `${endedAgoWords(e.daysLeft)}, renew or end it` : endsWords(e.daysLeft),
      pill: e.kind === 'ContractLapsed' ? 'pill-crit' : 'pill-warn',
      days: e.daysLeft,
      boss: false,
      amountCents: null,
      path: '/worlds',
    }));
}

/** Soonest first (overdue at the top), undated items after; then by player and title, so the order is stable. */
export function sortItems(items: readonly NeedsYouItem[]): NeedsYouItem[] {
  return [...items].sort((a, b) => {
    if (a.days !== b.days) {
      if (a.days === null) return 1;
      if (b.days === null) return -1;
      return a.days - b.days;
    }
    return a.entityName.localeCompare(b.entityName) || a.title.localeCompare(b.title) || a.key.localeCompare(b.key);
  });
}

/** A source that could not be loaded for a player. */
export interface NeedsYouFailure {
  entityName: string;
  source: NeedsYouSource;
}

/** "Could not load Levels for Acme LLC." One note per source, naming each player it failed for. */
export function failureNotes(failures: readonly NeedsYouFailure[], label: (source: NeedsYouSource) => string): string[] {
  return SOURCES.filter((s) => failures.some((f) => f.source === s)).map((s) => {
    const names = failures.filter((f) => f.source === s).map((f) => f.entityName);
    return `Could not load ${label(s)} for ${[...new Set(names)].join(' and ')}.`;
  });
}
