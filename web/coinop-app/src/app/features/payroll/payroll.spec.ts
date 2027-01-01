import { TestBed } from '@angular/core/testing';
import { Api } from '../../api/api';
import { createPayRun } from '../../api/fn/payroll/create-pay-run';
import { deletePayRun } from '../../api/fn/payroll/delete-pay-run';
import { getPayrollImportSettings } from '../../api/fn/payroll/get-payroll-import-settings';
import { listClientProgress } from '../../api/fn/clients/list-client-progress';
import { getIncomeVersusPayroll } from '../../api/fn/payroll/get-income-versus-payroll';
import { getPayrollTotals } from '../../api/fn/payroll/get-payroll-totals';
import { importPayRuns } from '../../api/fn/payroll/import-pay-runs';
import { listPayRuns } from '../../api/fn/payroll/list-pay-runs';
import { previewPayrollImport } from '../../api/fn/payroll/preview-payroll-import';
import { updatePayRun } from '../../api/fn/payroll/update-pay-run';
import { PayRunResponse } from '../../api/models/pay-run-response';
import { PayrollCsvMapping } from '../../api/models/payroll-csv-mapping';
import { PayrollImportPreview } from '../../api/models/payroll-import-preview';
import { PayrollTotals } from '../../api/models/payroll-totals';
import { SessionStore } from '../../core/session.store';
import { deferred, Deferred, FakeApi, settle } from '../../testing/fake-api';
import {
  buildDetails,
  cleanMapping,
  describeImport,
  formNetWarning,
  looksLikeANumber,
  monthLabel,
  netWarning,
  PayRunForm,
  toForm,
  yearOptions,
} from './payroll';
import { PayrollPage } from './payroll.page';

const BUSINESS = { id: 'b', kind: 'Business', name: 'Acme LLC', playerLabel: 'P1' };
const PERSONAL = { id: 'p', kind: 'Personal', name: 'Personal', playerLabel: 'P2' };
const THIS_YEAR = new Date().getFullYear();

function run(id: string, over: Partial<PayRunResponse> = {}): PayRunResponse {
  return {
    id,
    entityId: 'b',
    payDate: `${THIS_YEAR}-01-15`,
    periodStart: `${THIS_YEAR}-01-01`,
    periodEnd: `${THIS_YEAR}-01-15`,
    employeeLabel: 'Owner',
    grossCents: 500000,
    employeeTaxesCents: 110000,
    employerTaxesCents: 38250,
    feesCents: 4500,
    otherDeductionsCents: 25000,
    netCents: 365000,
    expectedNetCents: 365000,
    netMismatch: false,
    totalCostCents: 542750,
    source: 'Manual',
    ...over,
  };
}

function totals(year: number, gross = 500000, years: number[] = [year]): PayrollTotals {
  const t = { payRuns: 1, grossCents: gross, employeeTaxesCents: 0, employerTaxesCents: 0, feesCents: 0, otherDeductionsCents: 0, netCents: gross, totalCostCents: gross };
  return { year, months: [{ month: `${year}-01`, ...t }], yearTotal: { month: String(year), ...t }, years };
}

const FORM: PayRunForm = {
  payDate: '2031-01-15',
  periodStart: '2031-01-01',
  periodEnd: '2031-01-15',
  employeeLabel: '  Sample   Employee ',
  gross: '5,000.00',
  employeeTaxes: '1100',
  employerTaxes: '',
  fees: '45',
  otherDeductions: '250.00',
  net: '3650',
};

describe('payroll helpers (#43)', () => {
  it('builds the pay run to send, blank optional figures as 0', () => {
    expect(buildDetails(FORM)).toEqual({
      details: {
        payDate: '2031-01-15',
        periodStart: '2031-01-01',
        periodEnd: '2031-01-15',
        employeeLabel: 'Sample Employee',
        grossCents: 500000,
        employeeTaxesCents: 110000,
        employerTaxesCents: 0,
        feesCents: 4500,
        otherDeductionsCents: 25000,
        netCents: 365000,
      },
    });
  });

  it('refuses an ID-like label, a missing figure and a period that ends first', () => {
    expect(buildDetails({ ...FORM, employeeLabel: '900-12-3456' })).toEqual({
      error: 'Use a name or a label such as Owner. An ID or account number is never kept.',
    });
    expect(buildDetails({ ...FORM, employeeLabel: ' ' })).toEqual({ error: 'Enter who was paid, such as Owner.' });
    expect(buildDetails({ ...FORM, net: '' })).toEqual({ error: 'Enter the net pay as dollars and cents, like 1250.00.' });
    expect(buildDetails({ ...FORM, fees: '-4' })).toEqual({ error: 'Enter the fees as dollars and cents, like 1250.00.' });
    expect(buildDetails({ ...FORM, gross: '0' })).toEqual({ error: 'Enter the gross pay.' });
    expect(buildDetails({ ...FORM, periodEnd: '2030-12-31' })).toEqual({ error: 'The period ends before it starts.' });
    expect(looksLikeANumber('Owner')).toBe(false);
    expect(looksLikeANumber('Contractor #1234')).toBe(false);
    expect(looksLikeANumber('98-7654321')).toBe(true);
  });

  it('warns when net pay is not gross minus withheld and other deductions', () => {
    expect(formNetWarning(FORM)).toBeNull();
    expect(formNetWarning({ ...FORM, net: '3600' })).toBe(
      'Net pay $3,600.00 is not gross minus taxes withheld and other deductions ($3,650.00). Check the figures.',
    );
    // Not while a figure is still unreadable.
    expect(formNetWarning({ ...FORM, net: '36x' })).toBeNull();
    expect(netWarning(100, 100)).toBeNull();
  });

  it('turns a pay run back into the form, labels months and offers years', () => {
    expect(toForm(run('r1'))).toEqual({
      payDate: `${THIS_YEAR}-01-15`,
      periodStart: `${THIS_YEAR}-01-01`,
      periodEnd: `${THIS_YEAR}-01-15`,
      employeeLabel: 'Owner',
      gross: '5000.00',
      employeeTaxes: '1100.00',
      employerTaxes: '382.50',
      fees: '45.00',
      otherDeductions: '250.00',
      net: '3650.00',
    });
    expect(monthLabel('2031-03')).toBe('March');
    expect(monthLabel('2031')).toBe('Year 2031');
    expect(yearOptions([2029, 2031], 2030, 2031)).toEqual([2031, 2030, 2029]);
  });

  it('cleans the mapping and describes an import', () => {
    const m: PayrollCsvMapping = {
      payDateColumn: ' Check Date ',
      periodStartColumn: 'Begin',
      periodEndColumn: 'End',
      employeeColumn: 'Worker',
      grossColumn: 'Gross',
      employeeTaxesColumn: '  ',
      employerTaxesColumn: 'ER',
      feesColumn: '',
      otherDeductionsColumn: null,
      netColumn: 'Net',
      dateFormat: ' yyyy-MM-dd ',
      hasHeader: true,
      skipRows: 2.7,
      delimiter: ';',
    };
    expect(cleanMapping(m)).toEqual({
      ...m,
      payDateColumn: 'Check Date',
      employeeTaxesColumn: null,
      feesColumn: null,
      dateFormat: 'yyyy-MM-dd',
      skipRows: 2,
    });
    expect(describeImport({ imported: 1, alreadyRecorded: 2, duplicatesInFile: 0, unreadable: 0 })).toBe('Imported 1 pay run, skipped 2 already recorded.');
    expect(describeImport({ imported: 2, alreadyRecorded: 0, duplicatesInFile: 1, unreadable: 3 })).toBe(
      'Imported 2 pay runs, skipped 0 already recorded, 1 repeated in the file, 3 unreadable.',
    );
  });
});

describe('PayrollPage', () => {
  let api: FakeApi;
  let lists: Map<string, Deferred<PayRunResponse[]>[]>;
  let session: SessionStore;

  beforeEach(async () => {
    localStorage.clear();
    lists = new Map();
    api = new FakeApi()
      .on(listPayRuns, (p) => {
        const d = deferred<PayRunResponse[]>();
        const key = `${p.entityId}/${p.year}`;
        lists.set(key, [...(lists.get(key) ?? []), d]);
        return d.promise;
      })
      .on(getPayrollTotals, (p) => totals(p.year, p.entityId === 'b' ? 500000 : 100000, [p.year, 2020]));
    await TestBed.configureTestingModule({
      imports: [PayrollPage],
      providers: [{ provide: Api, useValue: api }],
    }).compileComponents();
    session = TestBed.inject(SessionStore);
    session.me.set({ displayName: 'Owner', tenantId: 't', entities: [BUSINESS, PERSONAL] });
    session.selectPlayer(BUSINESS.id);
  });

  async function render() {
    const fixture = TestBed.createComponent(PayrollPage);
    fixture.detectChanges();
    await settle();
    return fixture;
  }

  async function update(fixture: { detectChanges(): void }) {
    await settle();
    fixture.detectChanges();
    await settle();
    fixture.detectChanges();
  }

  const texts = (el: HTMLElement, id: string) => Array.from(el.querySelectorAll(`[data-testid="${id}"]`)).map((t) => t.textContent?.trim());
  const button = (el: HTMLElement, name: string) =>
    Array.from(el.querySelectorAll('button')).find((b) => (b.getAttribute('aria-label') ?? b.textContent?.trim()) === name) as HTMLButtonElement;
  const input = (el: HTMLElement, label: string) =>
    Array.from(el.querySelectorAll('label')).find((l) => l.querySelector('span')?.textContent?.trim().startsWith(label))!.querySelector(
      'input, select, textarea',
    ) as HTMLInputElement;
  const type = (el: HTMLElement, label: string, value: string) => {
    const field = input(el, label);
    field.value = value;
    field.dispatchEvent(new Event(field.tagName === 'SELECT' ? 'change' : 'input'));
  };
  const latest = (entity: string, year = THIS_YEAR) => lists.get(`${entity}/${year}`)!.at(-1)!;

  it('lists the player’s pay runs and totals for this year, and drops an older player’s late answer', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    const region = el.querySelector('section[aria-label^="Pay runs in"]')!;
    expect(region.getAttribute('aria-busy')).toBe('true');
    expect(api.calls.find((c) => c.fn === listPayRuns)!.params).toEqual({ entityId: 'b', year: THIS_YEAR });

    session.selectPlayer(PERSONAL.id);
    await update(fixture);
    latest('p').resolve([run('r2', { entityId: 'p', employeeLabel: 'Sample Employee', grossCents: 100000 })]);
    await settle();
    lists.get(`b/${THIS_YEAR}`)![0].resolve([run('r1')]);
    await update(fixture);

    expect(texts(el, 'payrun-employee')).toEqual(['Sample Employee']);
    expect(texts(el, 'payrun-gross')).toEqual(['$1,000.00']);
    expect(texts(el, 'year-gross')).toEqual(['$1,000.00']);
    expect(texts(el, 'total-month')).toEqual(['January', `Year ${THIS_YEAR}`]);
    expect(region.getAttribute('aria-busy')).toBe('false');
  });

  it('clears the rows while another year loads, and offers the years with pay runs', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b').resolve([run('r1')]);
    await update(fixture);
    expect(texts(el, 'payrun-employee')).toEqual(['Owner']);
    const year = el.querySelector<HTMLSelectElement>('[data-testid="payroll-year"]')!;
    expect(Array.from(year.options).map((o) => o.value)).toEqual([String(THIS_YEAR), '2020']);

    year.value = '2020';
    year.dispatchEvent(new Event('change'));
    await update(fixture);
    expect(texts(el, 'payrun-employee')).toEqual([]);
    expect(api.calls.at(-2)!.params).toEqual({ entityId: 'b', year: 2020 });
    latest('b', 2020).resolve([run('r0', { payDate: '2020-06-30', employeeLabel: 'Sample Employee' })]);
    await update(fixture);
    expect(texts(el, 'payrun-employee')).toEqual(['Sample Employee']);
  });

  it('shows contract income against payroll for the player and year, and offers the years with income (#44)', async () => {
    const zero = { payments: 0, incomeCents: 0, payRuns: 0, grossCents: 0, employerTaxesCents: 0, feesCents: 0, payrollCostCents: 0, leftCents: 0 };
    api.on(getIncomeVersusPayroll, (p) => ({
      entityId: p.entityId, year: p.year, through: null, months: [], toDate: { month: String(p.year), ...zero }, contracts: [], years: [2019],
    })).on(listClientProgress, () => []);
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b').resolve([run('r1')]);
    await update(fixture);
    expect(api.calls.find((c) => c.fn === getIncomeVersusPayroll)!.params).toEqual({ entityId: 'b', year: THIS_YEAR });
    expect(el.querySelector(`section[aria-label="Contract income and payroll for ${THIS_YEAR}"]`)).not.toBeNull();
    const year = el.querySelector<HTMLSelectElement>('[data-testid="payroll-year"]')!;
    expect(Array.from(year.options).map((o) => o.value)).toEqual([String(THIS_YEAR), '2020', '2019']);
  });

  it('marks a pay run whose net pay does not add up', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b').resolve([run('r1', { netCents: 360000, netMismatch: true })]);
    await update(fixture);
    const warning = el.querySelector('[data-testid="payrun-warning"]')!;
    expect(warning.textContent?.trim()).toBe('check net');
    expect(warning.getAttribute('title')).toContain('Net pay $3,600.00 is not gross minus taxes withheld and other deductions ($3,650.00)');
  });

  it('adds a pay run, warning about the net while it is typed, and saves it anyway', async () => {
    api.on(createPayRun, (p) => run('new', { ...p.body, netMismatch: true, expectedNetCents: 365000 }));
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b').resolve([]);
    await update(fixture);

    button(el, '+ ADD PAY RUN').click();
    await update(fixture);
    type(el, 'Pay date', `${THIS_YEAR}-01-15`);
    type(el, 'Period start', `${THIS_YEAR}-01-01`);
    type(el, 'Period end', `${THIS_YEAR}-01-15`);
    type(el, 'Employee', 'Owner');
    type(el, 'Gross pay', '5000');
    type(el, 'Taxes withheld', '1100');
    type(el, 'Other deductions', '250');
    type(el, 'Net pay', '3600');
    await update(fixture);
    expect(el.querySelector('[data-testid="payrun-form-warning"]')?.textContent).toContain('Net pay $3,600.00 is not gross');

    (el.querySelector('form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    await update(fixture);
    const call = api.calls.find((c) => c.fn === createPayRun)!;
    expect(call.params.entityId).toBe('b');
    expect(call.params.body).toEqual({
      payDate: `${THIS_YEAR}-01-15`,
      periodStart: `${THIS_YEAR}-01-01`,
      periodEnd: `${THIS_YEAR}-01-15`,
      employeeLabel: 'Owner',
      grossCents: 500000,
      employeeTaxesCents: 110000,
      employerTaxesCents: 0,
      feesCents: 0,
      otherDeductionsCents: 25000,
      netCents: 360000,
    });
    expect(el.querySelector('form')).toBeNull();
    expect(el.querySelector('[data-testid="payroll-notice"]')?.textContent).toContain('Saved. Net pay $3,600.00');
  });

  it('refuses an ID-like employee label without sending it', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b').resolve([]);
    await update(fixture);
    button(el, '+ ADD PAY RUN').click();
    await update(fixture);
    type(el, 'Period start', `${THIS_YEAR}-01-01`);
    type(el, 'Period end', `${THIS_YEAR}-01-15`);
    type(el, 'Employee', '900-12-3456');
    type(el, 'Gross pay', '5000');
    type(el, 'Net pay', '5000');
    (el.querySelector('form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    await update(fixture);
    expect(el.querySelector('form [role="alert"]')?.textContent).toContain('An ID or account number is never kept.');
    expect(api.calls.some((c) => c.fn === createPayRun)).toBe(false);
  });

  it('edits a pay run and shows the API’s refusal', async () => {
    api.on(updatePayRun, () => Promise.reject({ error: { title: 'A pay run with that pay date, employee and gross pay is already recorded.' } }));
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b').resolve([run('r1')]);
    await update(fixture);

    button(el, `Edit pay run of Jan 15, ${THIS_YEAR} for Owner`).click();
    await update(fixture);
    expect(input(el, 'Gross pay').value).toBe('5000.00');
    type(el, 'Fees', '50');
    (el.querySelector('form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    await update(fixture);
    const call = api.calls.find((c) => c.fn === updatePayRun)!;
    expect(call.params.id).toBe('r1');
    expect(call.params.entityId).toBe('b');
    expect(call.params.body.feesCents).toBe(5000);
    expect(el.querySelector('form [role="alert"]')?.textContent).toContain('already recorded');
  });

  it('asks before deleting, and No calls it off', async () => {
    api.on(deletePayRun, () => undefined);
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest('b').resolve([run('r1')]);
    await update(fixture);

    button(el, `Delete pay run of Jan 15, ${THIS_YEAR} for Owner`).click();
    await update(fixture);
    button(el, 'No').click();
    await update(fixture);
    expect(api.calls.some((c) => c.fn === deletePayRun)).toBe(false);

    button(el, `Delete pay run of Jan 15, ${THIS_YEAR} for Owner`).click();
    await update(fixture);
    button(el, 'Yes, delete').click();
    await update(fixture);
    expect(api.calls.find((c) => c.fn === deletePayRun)!.params).toEqual({ id: 'r1', entityId: 'b' });
  });

  describe('import', () => {
    const SAVED: PayrollCsvMapping = {
      payDateColumn: 'Check Date',
      periodStartColumn: 'Period Begin',
      periodEndColumn: 'Period End',
      employeeColumn: 'Worker',
      grossColumn: 'Gross',
      employeeTaxesColumn: 'EE Taxes',
      employerTaxesColumn: null,
      feesColumn: null,
      otherDeductionsColumn: null,
      netColumn: 'Net',
      dateFormat: 'M/d/yyyy',
      hasHeader: true,
      skipRows: 0,
      delimiter: ',',
    };
    const PREVIEW: PayrollImportPreview = {
      rows: [
        {
          line: 2,
          run: { ...run('x'), employeeLabel: 'Owner' },
          status: 'New',
          expectedNetCents: 365000,
          netMismatch: false,
        },
        {
          line: 3,
          run: { ...run('y'), employeeLabel: 'Owner', netCents: 1 },
          status: 'AlreadyRecorded',
          expectedNetCents: 365000,
          netMismatch: true,
        },
      ],
      newCount: 1,
      alreadyRecordedCount: 1,
      duplicateInFileCount: 0,
      problems: [{ line: 4, message: 'Line 4: the pay date does not match M/d/yyyy.' }],
      columns: [
        { number: 1, header: 'Check Date', mappedTo: 'payDate' },
        { number: 2, header: 'SSN', mappedTo: null },
        { number: 3, header: '', mappedTo: null },
      ],
    };

    async function openImport() {
      const fixture = await render();
      const el = fixture.nativeElement as HTMLElement;
      latest('b').resolve([]);
      await update(fixture);
      button(el, 'IMPORT CSV').click();
      await update(fixture);
      return { fixture, el };
    }

    async function chooseFile(fixture: { detectChanges(): void }, el: HTMLElement, text: string) {
      const file = new File([text], 'payroll.csv', { type: 'text/csv' });
      const picker = el.querySelector<HTMLInputElement>('input[type="file"]')!;
      Object.defineProperty(picker, 'files', { value: [file] });
      picker.dispatchEvent(new Event('change'));
      await update(fixture);
      await update(fixture);
    }

    it('starts from the player’s saved mapping, previews which columns are read, and imports the new rows', async () => {
      api
        .on(getPayrollImportSettings, () => ({ mapping: SAVED, saved: true }))
        .on(previewPayrollImport, () => PREVIEW)
        .on(importPayRuns, () => ({ imported: 1, alreadyRecorded: 1, duplicatesInFile: 0, unreadable: 1 }));
      const { fixture, el } = await openImport();
      expect(api.calls.find((c) => c.fn === getPayrollImportSettings)!.params).toEqual({ entityId: 'b' });
      expect(input(el, 'Gross pay column').value).toBe('Gross');
      expect(input(el, 'Fees column').value).toBe('');

      await chooseFile(fixture, el, 'Check Date,SSN\n');
      button(el, 'PREVIEW').click();
      await update(fixture);
      const sent = api.calls.find((c) => c.fn === previewPayrollImport)!.params;
      expect(sent.entityId).toBe('b');
      expect(sent.body.content).toBe('Check Date,SSN\n');
      expect(sent.body.mapping).toEqual(SAVED);

      expect(texts(el, 'payroll-column')).toEqual(['Check Date → Pay date', 'SSN → ignored, not kept', 'Column 3 → ignored, not kept']);
      expect(texts(el, 'payroll-preview-new')).toEqual(['1']);
      expect(texts(el, 'payroll-preview-recorded')).toEqual(['1']);
      expect(el.querySelectorAll('[data-testid="payroll-preview-warning"]').length).toBe(1);
      expect(el.textContent).toContain('Line 4: the pay date does not match M/d/yyyy.');

      button(el, 'IMPORT 1 PAY RUN').click();
      await update(fixture);
      expect(api.calls.find((c) => c.fn === importPayRuns)!.params.entityId).toBe('b');
      expect(texts(el, 'payroll-import-result')).toEqual(['Imported 1 pay run, skipped 1 already recorded, 1 unreadable.']);
      // The list and totals load again.
      expect(lists.get(`b/${THIS_YEAR}`)!.length).toBe(2);
    });

    it('drops the preview when the mapping changes, and shows the API’s refusal', async () => {
      api
        .on(getPayrollImportSettings, () => ({ mapping: SAVED, saved: false }))
        .on(previewPayrollImport, () => PREVIEW);
      const { fixture, el } = await openImport();
      await chooseFile(fixture, el, 'x');
      button(el, 'PREVIEW').click();
      await update(fixture);
      expect(texts(el, 'payroll-preview-new')).toEqual(['1']);

      type(el, 'Net pay column', 'Take Home');
      await update(fixture);
      expect(texts(el, 'payroll-preview-new')).toEqual([]);

      api.on(previewPayrollImport, () => Promise.reject({ error: { errors: { 'mapping.netColumn': ['Name the net pay column.'] } } }));
      type(el, 'Net pay column', '');
      button(el, 'PREVIEW').click();
      await update(fixture);
      expect(el.querySelector('[role="alert"]')?.textContent).toContain('Name the net pay column.');
    });

    it('closes when the player changes', async () => {
      api.on(getPayrollImportSettings, () => ({ mapping: SAVED, saved: true }));
      const { fixture, el } = await openImport();
      expect(el.querySelector('co-payroll-import')).not.toBeNull();
      session.selectPlayer(PERSONAL.id);
      await update(fixture);
      expect(el.querySelector('co-payroll-import')).toBeNull();
    });
  });
});
