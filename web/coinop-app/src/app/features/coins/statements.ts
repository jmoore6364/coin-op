import { CsvMapping } from '../../api/models/csv-mapping';
import { StatementFormat } from '../../api/models/statement-format';
import { StatementImportResult } from '../../api/models/statement-import-result';

/** Same rule as the API: OFX/QFX by extension or content, anything else is CSV. */
export function detectFormat(fileName: string, content: string): StatementFormat {
  const name = fileName.toLowerCase();
  if (name.endsWith('.ofx') || name.endsWith('.qfx')) return 'Ofx';
  if (name.endsWith('.csv')) return 'Csv';
  return /OFXHEADER|<OFX>/i.test(content) ? 'Ofx' : 'Csv';
}

export const DELIMITERS: readonly { value: string; label: string }[] = [
  { value: ',', label: 'Comma' },
  { value: ';', label: 'Semicolon' },
  { value: 'tab', label: 'Tab' },
  { value: '|', label: 'Pipe' },
];

export const MAX_STATEMENT_BYTES = 2_000_000;

/** A mapping with blanks trimmed, the column fields that do not apply to the amount style left out. */
export function cleanMapping(m: CsvMapping): CsvMapping {
  const signed = m.amountStyle === 'SignedAmount';
  const blank = (s: string | null) => (s ?? '').trim() || null;
  return {
    ...m,
    dateColumn: m.dateColumn.trim(),
    dateFormat: m.dateFormat.trim(),
    descriptionColumn: m.descriptionColumn.trim(),
    amountColumn: signed ? blank(m.amountColumn) : null,
    debitColumn: signed ? null : blank(m.debitColumn),
    creditColumn: signed ? null : blank(m.creditColumn),
    chargesArePositive: signed && m.chargesArePositive,
    skipRows: Math.max(0, Math.trunc(Number(m.skipRows) || 0)),
  };
}

function rows(n: number): string {
  return `${n} row${n === 1 ? '' : 's'}`;
}

export function describeResult(r: StatementImportResult): string {
  const parts = [`Imported ${rows(r.imported)}`, `skipped ${r.skipped} already imported`];
  if (r.unreadable > 0) parts.push(`${r.unreadable} unreadable`);
  return parts.join(', ') + '.';
}
