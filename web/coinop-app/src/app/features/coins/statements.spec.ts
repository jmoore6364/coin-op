import { CsvMapping } from '../../api/models/csv-mapping';
import { cleanMapping, describeResult, detectFormat } from './statements';

describe('statement helpers', () => {
  it('detects OFX/QFX by extension or content, otherwise CSV', () => {
    expect(detectFormat('card.QFX', '')).toBe('Ofx');
    expect(detectFormat('bank.ofx', '')).toBe('Ofx');
    expect(detectFormat('export.csv', '<OFX>')).toBe('Csv');
    expect(detectFormat('download', 'OFXHEADER:100')).toBe('Ofx');
    expect(detectFormat('download', 'Date,Amount')).toBe('Csv');
  });

  it('keeps only the amount columns for the chosen style', () => {
    const m: CsvMapping = {
      dateColumn: ' Date ',
      dateFormat: 'M/d/yyyy ',
      descriptionColumn: 'Description',
      amountStyle: 'DebitAndCredit',
      amountColumn: 'Amount',
      debitColumn: ' Debit ',
      creditColumn: '',
      chargesArePositive: true,
      skipRows: 2.7,
      hasHeader: true,
      delimiter: ',',
    };

    expect(cleanMapping(m)).toEqual({
      ...m,
      dateColumn: 'Date',
      dateFormat: 'M/d/yyyy',
      amountColumn: null,
      debitColumn: 'Debit',
      creditColumn: null,
      chargesArePositive: false,
      skipRows: 2,
    });
  });

  it('reports imported and skipped counts', () => {
    expect(describeResult({ imported: 1, skipped: 0, unreadable: 0, periods: [] })).toBe('Imported 1 row, skipped 0 already imported.');
    expect(describeResult({ imported: 3, skipped: 2, unreadable: 1, periods: [] })).toBe(
      'Imported 3 rows, skipped 2 already imported, 1 unreadable.',
    );
  });
});
