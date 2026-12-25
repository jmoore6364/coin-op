import { PdfStatementResponse } from '../../api/models/pdf-statement-response';
import { centsToSignedInput, checkDrafts, describeFinished, draftsFrom, isPdfFile, parseSignedDollars, pdfStatusPill } from './pdf-review';

function statement(overrides: Partial<PdfStatementResponse> = {}): PdfStatementResponse {
  return {
    id: 's1',
    accountId: 'a1',
    entityId: 'e1',
    fileName: 'statement.pdf',
    length: 100,
    status: 'NeedsReview',
    uploadedAt: '2026-12-25T10:00:00Z',
    readAt: '2026-12-25T10:00:05Z',
    note: null,
    dropped: 0,
    rows: [
      { postedOn: '2026-11-03', description: 'Sample Grocery', amountCents: -4215, alreadyImported: true },
      { postedOn: '2026-11-15', description: 'Sample Payroll', amountCents: 180000, alreadyImported: false },
    ],
    newCount: 1,
    alreadyImportedCount: 1,
    finishedAt: null,
    importedCount: null,
    skippedCount: null,
    ...overrides,
  };
}

describe('PDF statement review helpers', () => {
  it('tells a PDF by its type or name', () => {
    expect(isPdfFile({ name: 'Nov.PDF', type: '' })).toBe(true);
    expect(isPdfFile({ name: 'download', type: 'application/pdf' })).toBe(true);
    expect(isPdfFile({ name: 'export.csv', type: 'text/csv' })).toBe(false);
  });

  it('reads signed amounts without floating point', () => {
    expect(parseSignedDollars('-42.15')).toBe(-4215);
    expect(parseSignedDollars('(42.15)')).toBe(-4215);
    expect(parseSignedDollars('$1,800.00')).toBe(180000);
    expect(parseSignedDollars('+3')).toBe(300);
    expect(parseSignedDollars('abc')).toBeNull();
    expect(centsToSignedInput(-4215)).toBe('-42.15');
    expect(centsToSignedInput(180000)).toBe('1800.00');
  });

  it('starts with rows already imported left out', () => {
    const drafts = draftsFrom(statement());
    expect(drafts.map((d) => d.include)).toEqual([false, true]);
    expect(drafts[0].amount).toBe('-42.15');
  });

  it('checks the included rows only', () => {
    const drafts = draftsFrom(statement());
    expect(checkDrafts(drafts)).toEqual({ rows: [{ postedOn: '2026-11-15', description: 'Sample Payroll', amountCents: 180000 }] });

    drafts[1].amount = '0';
    expect(checkDrafts(drafts)).toEqual({ error: 'Row 2: enter the amount, like -42.15 for money out.' });
    drafts[1].include = false;
    expect(checkDrafts(drafts)).toEqual({ error: 'Pick at least one row to import.' });
    drafts[0].include = true;
    drafts[0].description = ' ';
    expect(checkDrafts(drafts)).toEqual({ error: 'Row 1: enter the description.' });
  });

  it('describes a finished import and picks pills', () => {
    expect(describeFinished(statement({ status: 'Imported', importedCount: 1, skippedCount: 1 }))).toBe('Imported 1 row, skipped 1 already imported.');
    expect(describeFinished(statement({ status: 'Imported', importedCount: 3, skippedCount: 0 }))).toBe('Imported 3 rows.');
    expect(pdfStatusPill('NeedsReview')).toBe('pill-warn');
    expect(pdfStatusPill('NotSetUp')).toBe('pill-crit');
  });
});
