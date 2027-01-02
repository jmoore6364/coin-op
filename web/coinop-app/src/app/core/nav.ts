/** Every area of the app, with its plain name and its Coin-Op (arcade) name. */
export interface NavItem {
  path: string;
  plain: string;
  arcade: string;
  icon: string;
  /** The roadmap phase that builds this area (0 = the foundation). */
  phase: number;
  /** True once the area's screens exist. The sidebar marks only the areas still to come, with "soon". */
  built: boolean;
  summary: string;
}

/** The sidebar tag for an area: "soon" until it is built, nothing after. */
export function navTag(item: NavItem): string | null {
  return item.built ? null : 'soon';
}

export const NAV: readonly NavItem[] = [
  { path: 'home', plain: 'Home', arcade: 'Arcade', icon: '▶', phase: 0, built: true, summary: 'Everything that needs you this week.' },
  { path: 'levels', plain: 'Deadlines', arcade: 'Levels', icon: '◷', phase: 2, built: true, summary: 'Filings, renewals and client requirements. Clear each level on time to keep your streak.' },
  { path: 'worlds', plain: 'Clients', arcade: 'Worlds', icon: '⚑', phase: 3, built: true, summary: 'Clients and contracts, with income received against expected.' },
  { path: 'inventory', plain: 'Documents', arcade: 'Inventory', icon: '▤', phase: 2, built: true, summary: 'The document vault. Power-ups (W-9, COI, good standing) attach in one click.' },
  { path: 'review', plain: 'To review', arcade: 'Loot', icon: '◈', phase: 4, built: true, summary: 'What the intake worker read from new documents, waiting for you: confirm it, change the kind or reject it. Nothing is filed before you confirm.' },
  { path: 'coins', plain: 'Money', arcade: 'Coins', icon: '◎', phase: 1, built: true, summary: 'Coins in and out: bank statement import into the event-sourced ledger.' },
  { path: 'receipts', plain: 'Receipts', arcade: 'Tickets', icon: '✎', phase: 1, built: true, summary: 'Receipt photos and PDFs, uploaded from the browser or a phone.' },
  { path: 'lives', plain: 'Subscriptions', arcade: 'Lives', icon: '♥', phase: 1, built: true, summary: 'Every recurring charge. One unused for 60 days drains a life until you review it.' },
  { path: 'payroll', plain: 'Payroll', arcade: 'Payroll', icon: '⧉', phase: 3, built: true, summary: 'Pay runs as the payroll provider reported them: gross, taxes, fees and net, by month and year, set against contract income.' },
];
