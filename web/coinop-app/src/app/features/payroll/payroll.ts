import { ClientProgressResponse } from '../../api/models/client-progress-response';
import { PayRunDetails } from '../../api/models/pay-run-details';
import { PayRunResponse } from '../../api/models/pay-run-response';
import { PayrollCsvMapping } from '../../api/models/payroll-csv-mapping';
import { PayrollImportResult } from '../../api/models/payroll-import-result';
import { PayrollPreviewStatus } from '../../api/models/payroll-preview-status';
import { centsToInput, formatCents, parseDollars } from '../lives/money';

/**
 * Payroll (#43) helpers. Coin-Op records pay runs; it never runs payroll. Amounts are whole cents, and the employee is a free-text
 * label (such as Owner), never an ID or account number.
 */

/** The figures of a pay run in the order the page shows them, with their plain names. */
export const AMOUNT_FIELDS = [
  { key: 'gross', label: 'Gross pay' },
  { key: 'employeeTaxes', label: 'Taxes withheld' },
  { key: 'employerTaxes', label: 'Employer taxes' },
  { key: 'fees', label: 'Fees' },
  { key: 'otherDeductions', label: 'Other deductions' },
  { key: 'net', label: 'Net pay' },
] as const;

export type AmountKey = (typeof AMOUNT_FIELDS)[number]['key'];

/** What the pay run form holds: days as YYYY-MM-DD, amounts as typed. */
export interface PayRunForm {
  payDate: string;
  periodStart: string;
  periodEnd: string;
  employeeLabel: string;
  gross: string;
  employeeTaxes: string;
  employerTaxes: string;
  fees: string;
  otherDeductions: string;
  net: string;
}

/** Same rule as the API: five or more digits in a row, also with spaces, dashes, dots or slashes between them. */
export function looksLikeANumber(text: string): boolean {
  return /\d(?:[\s\-./]?\d){4,}/.test(text);
}

/** Cents of an amount field; a blank optional one is 0. Null when it is not an amount. */
function cents(text: string, required: boolean): number | null {
  if (!text.trim()) return required ? null : 0;
  return parseDollars(text);
}

/** The pay run to send, or the first thing wrong with the form, in words. */
export function buildDetails(v: PayRunForm): { details: PayRunDetails } | { error: string } {
  const label = v.employeeLabel.trim().replace(/\s+/g, ' ');
  if (!label) return { error: 'Enter who was paid, such as Owner.' };
  if (looksLikeANumber(label)) return { error: 'Use a name or a label such as Owner. An ID or account number is never kept.' };
  if (!v.payDate || !v.periodStart || !v.periodEnd) return { error: 'Enter the pay date and the pay period.' };
  if (v.periodEnd < v.periodStart) return { error: 'The period ends before it starts.' };

  const amounts = {} as Record<AmountKey, number>;
  for (const f of AMOUNT_FIELDS) {
    const value = cents(v[f.key], f.key === 'gross' || f.key === 'net');
    if (value === null) return { error: `Enter the ${f.label.toLowerCase()} as dollars and cents, like 1250.00.` };
    amounts[f.key] = value;
  }
  if (amounts.gross === 0) return { error: 'Enter the gross pay.' };

  return {
    details: {
      payDate: v.payDate,
      periodStart: v.periodStart,
      periodEnd: v.periodEnd,
      employeeLabel: label,
      grossCents: amounts.gross,
      employeeTaxesCents: amounts.employeeTaxes,
      employerTaxesCents: amounts.employerTaxes,
      feesCents: amounts.fees,
      otherDeductionsCents: amounts.otherDeductions,
      netCents: amounts.net,
    },
  };
}

/** A saved pay run back into the form, for editing. */
export function toForm(r: PayRunResponse): PayRunForm {
  return {
    payDate: r.payDate,
    periodStart: r.periodStart,
    periodEnd: r.periodEnd,
    employeeLabel: r.employeeLabel,
    gross: centsToInput(r.grossCents),
    employeeTaxes: centsToInput(r.employeeTaxesCents),
    employerTaxes: centsToInput(r.employerTaxesCents),
    fees: centsToInput(r.feesCents),
    otherDeductions: centsToInput(r.otherDeductionsCents),
    net: centsToInput(r.netCents),
  };
}

/** Gross minus taxes withheld and other deductions: what net pay should be. */
export function expectedNet(d: Pick<PayRunDetails, 'grossCents' | 'employeeTaxesCents' | 'otherDeductionsCents'>): number {
  return d.grossCents - d.employeeTaxesCents - d.otherDeductionsCents;
}

/** The warning for a net pay that does not add up, or null when it does. It is only a warning: the pay run saves either way. */
export function netWarning(netCents: number, expectedNetCents: number): string | null {
  if (netCents === expectedNetCents) return null;
  return `Net pay ${formatCents(netCents)} is not gross minus taxes withheld and other deductions (${formatCents(expectedNetCents)}). Check the figures.`;
}

/** The form's net warning while typing, once every figure it needs reads as an amount. */
export function formNetWarning(v: PayRunForm): string | null {
  const gross = cents(v.gross, true);
  const withheld = cents(v.employeeTaxes, false);
  const other = cents(v.otherDeductions, false);
  const net = cents(v.net, true);
  if (gross === null || withheld === null || other === null || net === null) return null;
  return netWarning(net, expectedNet({ grossCents: gross, employeeTaxesCents: withheld, otherDeductionsCents: other }));
}

/** "2031-01" -> "January"; the year row's "2031" -> "Year 2031". */
export function monthLabel(month: string): string {
  if (/^\d{4}$/.test(month)) return `Year ${month}`;
  const [y, m] = month.split('-').map(Number);
  return new Date(y, m - 1, 1).toLocaleDateString('en-US', { month: 'long' });
}

/** The years to offer: those with pay runs, this year and the one picked, newest first. */
export function yearOptions(withRuns: readonly number[], thisYear: number, picked: number): number[] {
  return [...new Set([...withRuns, thisYear, picked])].sort((a, b) => b - a);
}

/** What each mapped figure is called on the page, by the API's field name. */
export const FIELD_LABEL: Record<string, string> = {
  payDate: 'Pay date',
  periodStart: 'Period start',
  periodEnd: 'Period end',
  employeeLabel: 'Employee',
  grossCents: 'Gross pay',
  employeeTaxesCents: 'Taxes withheld',
  employerTaxesCents: 'Employer taxes',
  feesCents: 'Fees',
  otherDeductionsCents: 'Other deductions',
  netCents: 'Net pay',
};

export const PREVIEW_STATUS: Record<PayrollPreviewStatus, { label: string; pill: string }> = {
  New: { label: 'new', pill: 'pill-good' },
  AlreadyRecorded: { label: 'already recorded', pill: 'pill-idle' },
  DuplicateInFile: { label: 'repeated in file', pill: 'pill-idle' },
};

/** The mapping form's fields, with blanks trimmed and blank optional columns left out. */
export function cleanMapping(m: PayrollCsvMapping): PayrollCsvMapping {
  const blank = (s: string | null) => (s ?? '').trim() || null;
  return {
    ...m,
    payDateColumn: m.payDateColumn.trim(),
    periodStartColumn: m.periodStartColumn.trim(),
    periodEndColumn: m.periodEndColumn.trim(),
    employeeColumn: m.employeeColumn.trim(),
    grossColumn: m.grossColumn.trim(),
    employeeTaxesColumn: blank(m.employeeTaxesColumn),
    employerTaxesColumn: blank(m.employerTaxesColumn),
    feesColumn: blank(m.feesColumn),
    otherDeductionsColumn: blank(m.otherDeductionsColumn),
    netColumn: m.netColumn.trim(),
    dateFormat: m.dateFormat.trim(),
    skipRows: Math.max(0, Math.trunc(Number(m.skipRows) || 0)),
  };
}

function runs(n: number): string {
  return `${n} pay run${n === 1 ? '' : 's'}`;
}

export function describeImport(r: PayrollImportResult): string {
  const parts = [`Imported ${runs(r.imported)}`, `skipped ${r.alreadyRecorded} already recorded`];
  if (r.duplicatesInFile > 0) parts.push(`${r.duplicatesInFile} repeated in the file`);
  if (r.unreadable > 0) parts.push(`${r.unreadable} unreadable`);
  return parts.join(', ') + '.';
}

/** A contract's name on the income view: its title and its client's name, from Worlds (Clients). */
export interface ContractName {
  title: string;
  clientName: string;
}

/** Contract names by contract id, from Worlds' client progress (every signed contract of the player's clients). */
export function contractNames(progress: readonly ClientProgressResponse[]): Map<string, ContractName> {
  const names = new Map<string, ContractName>();
  for (const c of progress) for (const k of c.contracts) names.set(k.contractId, { title: k.title, clientName: c.clientName });
  return names;
}

/** The last row of the income view: "Year to date" while the year is still running, "Year 2031" for a whole past year. */
export function toDateLabel(year: number, through: string | null): string {
  return through === `${year}-12-31` ? `Year ${year}` : 'Year to date';
}
