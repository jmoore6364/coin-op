import { categoryLabel, fillLast, monthLabel, parseCategories, singleCategory, splitLines, splitProblem, splitRemaining } from './transactions';

describe('transaction helpers', () => {
  it('names months', () => {
    expect(monthLabel('2026-03')).toBe('March 2026');
    expect(monthLabel('2026-12')).toBe('December 2026');
  });

  it('labels the missing category', () => {
    expect(categoryLabel(null)).toBe('Uncategorized');
    expect(categoryLabel('Software')).toBe('Software');
  });

  it('shows one category, uncategorized, or a split', () => {
    expect(singleCategory([])).toBe('');
    expect(singleCategory([{ category: 'Meals', amountCents: -100 }])).toBe('Meals');
    expect(
      singleCategory([
        { category: 'Meals', amountCents: -60 },
        { category: 'Travel', amountCents: -40 },
      ]),
    ).toBeNull();
  });

  it('gives split lines the sign of the transaction, in whole cents', () => {
    expect(splitLines(-12000, [{ category: 'Software', amount: '80.01' }, { category: 'Office', amount: '39.99' }])).toEqual([
      { category: 'Software', amountCents: -8001 },
      { category: 'Office', amountCents: -3999 },
    ]);
    expect(splitLines(5000, [{ category: 'Income', amount: '50' }])).toEqual([{ category: 'Income', amountCents: 5000 }]);
    expect(splitLines(-100, [{ category: 'Fees', amount: 'abc' }])).toBeNull();
  });

  it('counts what is left to assign', () => {
    expect(splitRemaining(-1000, [{ category: 'A', amount: '3.33' }, { category: 'B', amount: '3.33' }])).toBe(-334);
    expect(splitRemaining(-1000, [{ category: 'A', amount: '6.67' }, { category: 'B', amount: '3.33' }])).toBe(0);
  });

  it('fills the last line with what is left', () => {
    const drafts = [
      { category: 'Software', amount: '80.01' },
      { category: 'Office', amount: '' },
    ];
    expect(fillLast(-12000, drafts)[1].amount).toBe('39.99');
    expect(fillLast(-12000, [{ category: 'A', amount: '120' }, { category: 'B', amount: '5' }])[1].amount).toBe('5');
    expect(fillLast(-12000, [{ category: 'A', amount: 'x' }, { category: 'B', amount: '' }])[1].amount).toBe('');
  });

  it('explains why a split cannot be saved', () => {
    const ok = [
      { category: 'Software', amount: '6' },
      { category: 'Office', amount: '4' },
    ];
    expect(splitProblem(-1000, ok)).toBeNull();
    expect(splitProblem(-1000, [ok[0]])).toContain('two lines');
    expect(splitProblem(-1000, [ok[0], { category: '', amount: '4' }])).toContain('category');
    expect(splitProblem(-1000, [ok[0], { category: 'software', amount: '4' }])).toContain('one line only');
    expect(splitProblem(-1000, [ok[0], { category: 'Office', amount: '3.99' }])).toContain('add up');
    expect(splitProblem(-1000, [{ category: 'Software', amount: '10' }, { category: 'Office', amount: '0' }])).toContain('needs an amount');
  });

  it('reads one category per line', () => {
    expect(parseCategories(' Software \n\nOffice\r\nPets ')).toEqual(['Software', 'Office', 'Pets']);
  });
});
