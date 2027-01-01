/**
 * Arcade-mode labels (#35): every arcade word in the app has a plain name, for an invited CPA or anyone who prefers it.
 * Areas (Lives, Coins, Inventory, Levels...) have theirs in nav.ts; the words used inside pages are here.
 */
export interface Label {
  plain: string;
  arcade: string;
}

/** The label in the current mode's words. */
export function pickLabel(label: Label, arcade: boolean): string {
  return arcade ? label.arcade : label.plain;
}

/** Words used across pages. A "player" is an entity: a business or Personal. */
export const TERMS = {
  player: { arcade: 'player', plain: 'entity' },
  players: { arcade: 'players', plain: 'entities' },
  Player: { arcade: 'Player', plain: 'Entity' },
  thisPlayer: { arcade: 'This player', plain: 'This entity' },
  anotherPlayer: { arcade: 'another player', plain: 'another entity' },
  otherPlayers: { arcade: 'other players', plain: 'other entities' },
  unknownPlayer: { arcade: 'Unknown player', plain: 'Unknown entity' },
  switchPlayer: { arcade: 'Switch player (business or personal)', plain: 'Switch entity (business or personal)' },
  settings: { arcade: 'Options', plain: 'Settings' },
  gameOver: { arcade: 'GAME OVER?', plain: 'OFFLINE' },
  insertCoin: { arcade: 'INSERT COIN', plain: 'SEND TEST' },
  powerUps: { arcade: 'Power-ups', plain: 'Pinned documents' },
  contractCoins: { arcade: 'Where the contract coins go', plain: 'Contract income and payroll' },
} as const satisfies Record<string, Label>;

export type Term = keyof typeof TERMS;
