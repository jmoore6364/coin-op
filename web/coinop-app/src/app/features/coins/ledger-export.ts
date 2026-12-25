import { ExportLedger$Params } from '../../api/fn/ledger/export-ledger';

export type ExportMode = 'month' | 'range';

/** The month before the one a yyyy-MM-dd day is in, as yyyy-MM: usually the one being handed over. */
export function previousMonth(day: string): string {
  const [y, m] = day.split('-').map(Number);
  return m === 1 ? `${y - 1}-12` : `${y}-${String(m - 1).padStart(2, '0')}`;
}

/** The API parameters for one export, or a message for what is missing. */
export function exportParams(
  entityId: string,
  mode: ExportMode,
  month: string,
  from: string,
  to: string,
): ExportLedger$Params | { error: string } {
  if (mode === 'month') {
    return /^\d{4}-(0[1-9]|1[0-2])$/.test(month) ? { entityId, month } : { error: 'Pick a month to export.' };
  }
  const day = /^\d{4}-\d{2}-\d{2}$/;
  if (!day.test(from) || !day.test(to)) return { error: 'Enter the first and last day to export.' };
  if (to < from) return { error: 'The last day comes before the first.' };
  return { entityId, from, to };
}

/** The file name the API gave in Content-Disposition, or the fallback. */
export function fileNameFrom(contentDisposition: string | null, fallback: string): string {
  if (!contentDisposition) return fallback;
  const star = /filename\*=UTF-8''([^;]+)/i.exec(contentDisposition);
  if (star) {
    try {
      return decodeURIComponent(star[1].trim());
    } catch {
      /* fall through to the plain name */
    }
  }
  const plain = /filename="?([^";]+)"?/i.exec(contentDisposition);
  return plain ? plain[1].trim() : fallback;
}
