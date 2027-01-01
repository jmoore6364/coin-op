import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Api } from '../../api/api';
import { addClientRequirement } from '../../api/fn/clients/add-client-requirement';
import { deleteClientRequirement } from '../../api/fn/clients/delete-client-requirement';
import { listClientRequirements } from '../../api/fn/clients/list-client-requirements';
import { renewClientRequirement } from '../../api/fn/clients/renew-client-requirement';
import { updateClientRequirement } from '../../api/fn/clients/update-client-requirement';
import { listVaultDocuments } from '../../api/fn/documents/list-vault-documents';
import { ClientRequirementResponse } from '../../api/models/client-requirement-response';
import { VaultDocumentResponse } from '../../api/models/vault-document-response';
import { SessionStore } from '../../core/session.store';
import { deferred, Deferred, FakeApi, settle } from '../../testing/fake-api';
import { ClientRequirements } from './client-requirements';
import {
  documentLabel,
  nextRenewBy,
  onLevelsLabel,
  renewByLabel,
  REQUIREMENT_RECURRENCE_LABEL,
  REQUIREMENT_RECURRENCES,
  REQUIREMENT_TYPE_LABEL,
  REQUIREMENT_TYPES,
} from './requirements';

function requirement(id: string, name: string, over: Partial<ClientRequirementResponse> = {}): ClientRequirementResponse {
  return {
    id, entityId: 'b', clientId: 'c1', type: 'CertificateOfInsurance', name, renewBy: '2027-03-31', recurrence: 'Yearly',
    documentId: null, notes: null, daysLeft: 90, status: 'Current', onLevels: false, lastRenewedOn: null, anchorDay: 31, ...over,
  };
}

function vaultDoc(id: string, title: string, isIdDocument = false): VaultDocumentResponse {
  return { id, title, isIdDocument } as VaultDocumentResponse;
}

describe('requirements helpers (#42)', () => {
  it('labels every type and recurrence', () => {
    for (const t of REQUIREMENT_TYPES) expect(REQUIREMENT_TYPE_LABEL[t]).toBeTruthy();
    for (const r of REQUIREMENT_RECURRENCES) expect(REQUIREMENT_RECURRENCE_LABEL[r]).toBeTruthy();
    expect(REQUIREMENT_TYPE_LABEL.WorkersCompForm).toBe("Workers' comp form");
    expect(REQUIREMENT_RECURRENCE_LABEL.None).toBe('Once');
  });

  it('says how long is left, and where its deadline went, in arcade and plain words', () => {
    expect(renewByLabel(0)).toBe('Due today');
    expect(renewByLabel(1)).toBe('1 day left');
    expect(renewByLabel(-3)).toBe('3 days overdue');
    expect(onLevelsLabel(true)).toBe('On Levels');
    expect(onLevelsLabel(false)).toBe('On Deadlines');
  });

  it('names the linked document, or says it is no longer there', () => {
    const titles = new Map([['d1', 'Sample COI']]);
    expect(documentLabel('d1', titles, true)).toBe('Sample COI');
    expect(documentLabel('d9', titles, true)).toBe('Linked document (not in Inventory)');
    expect(documentLabel('d9', titles, false)).toBe('Linked document (not in Documents)');
    expect(documentLabel(null, titles, true)).toBe('');
  });

  it('works out the next renew-by date one period on, keeping to month end', () => {
    expect(nextRenewBy('2027-03-31', 'Yearly')).toBe('2028-03-31');
    expect(nextRenewBy('2027-01-31', 'Monthly')).toBe('2027-02-28');
    expect(nextRenewBy('2027-11-30', 'Quarterly')).toBe('2028-02-29');
    expect(nextRenewBy('2027-03-31', 'None')).toBeNull();
  });

  it('keeps to the anchor day the API stored, not the current renew-by day', () => {
    // Anchored on the 31st and now due on Feb 28: the next one is Mar 31, not Mar 28.
    expect(nextRenewBy('2027-02-28', 'Monthly', 31)).toBe('2027-03-31');
    expect(nextRenewBy('2027-02-28', 'Monthly', 30)).toBe('2027-03-30');
    expect(nextRenewBy('2027-11-30', 'Quarterly', 31)).toBe('2028-02-29');
    expect(nextRenewBy('2027-02-28', 'Monthly')).toBe('2027-03-28');
    expect(nextRenewBy('2027-02-28', 'None', 31)).toBeNull();
  });
});

@Component({
  imports: [ClientRequirements],
  template: `<co-client-requirements [entityId]="entity()" [clientId]="client()" clientName="Sample Client" />`,
})
class Host {
  readonly entity = signal('b');
  readonly client = signal('c1');
}

describe('ClientRequirements (#42)', () => {
  let api: FakeApi;
  let loads: { params: { entityId: string; clientId: string }; answer: Deferred<ClientRequirementResponse[]> }[];
  let session: SessionStore;

  beforeEach(async () => {
    loads = [];
    api = new FakeApi()
      .on(listClientRequirements, (params) => {
        const answer = deferred<ClientRequirementResponse[]>();
        loads.push({ params, answer });
        return answer.promise;
      })
      .on(listVaultDocuments, () => [vaultDoc('d2', 'Sample W-9'), vaultDoc('d1', 'Sample COI'), vaultDoc('id1', 'Sample passport', true)]);
    await TestBed.configureTestingModule({ imports: [Host], providers: [{ provide: Api, useValue: api }] }).compileComponents();
    session = TestBed.inject(SessionStore);
    session.arcadeMode.set(true);
  });

  async function render() {
    const fixture = TestBed.createComponent(Host);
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
  const setValue = (el: HTMLElement, selector: string, value: string) => {
    const input = el.querySelector(selector) as HTMLInputElement | HTMLSelectElement;
    input.value = value;
    input.dispatchEvent(new Event(input.tagName === 'SELECT' ? 'change' : 'input'));
  };

  it('lists the requirements with their status, their deadline and the linked document', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    expect(loads[0].params).toEqual({ entityId: 'b', clientId: 'c1' });
    expect(el.querySelector('section')!.getAttribute('aria-busy')).toBe('true');

    loads[0].answer.resolve([
      requirement('r1', 'Certificate of insurance', { daysLeft: 12, status: 'DueSoon', onLevels: true, documentId: 'd1' }),
      requirement('r2', 'Sample safety plan', { type: 'Other', daysLeft: -2, status: 'Overdue', recurrence: 'None', documentId: 'gone' }),
    ]);
    await update(fixture);

    expect(el.querySelector('section')!.getAttribute('aria-busy')).toBe('false');
    expect(texts(el, 'requirement-name')).toEqual(['Certificate of insurance', 'Sample safety plan']);
    expect(texts(el, 'requirement-status')).toEqual(['12 days left', '2 days overdue']);
    expect(el.querySelectorAll('[data-testid="requirement-status"]')[0].classList).toContain('pill-warn');
    expect(el.querySelectorAll('[data-testid="requirement-status"]')[1].classList).toContain('pill-crit');
    expect(texts(el, 'requirement-on-levels')).toEqual(['On Levels']);
    expect(texts(el, 'requirement-document')).toEqual(['Sample COI', 'Linked document (not in Inventory)']);
    expect(texts(el, 'requirement-recurrence')).toEqual(['Yearly', 'Once']);

    session.arcadeMode.set(false);
    fixture.detectChanges();
    expect(texts(el, 'requirement-on-levels')).toEqual(['On Deadlines']);
  });

  it('drops an older client\u2019s answer and clears its rows while the new one loads', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    loads[0].answer.resolve([requirement('r1', 'Certificate of insurance')]);
    await update(fixture);
    expect(texts(el, 'requirement-name')).toEqual(['Certificate of insurance']);

    const host = fixture.componentInstance;
    host.client.set('c2');
    await update(fixture);
    expect(texts(el, 'requirement-name')).toEqual([]);
    host.client.set('c3');
    await update(fixture);
    loads[2].answer.resolve([requirement('r3', 'W-9', { clientId: 'c3' })]);
    loads[1].answer.resolve([requirement('r2', 'Bank proof', { clientId: 'c2' })]);
    await update(fixture);
    expect(texts(el, 'requirement-name')).toEqual(['W-9']);
  });

  it('adds a requirement linked to an Inventory document, but never offers an ID document', async () => {
    const added: unknown[] = [];
    api.on(addClientRequirement, (p) => {
      added.push(p);
      return requirement('r9', 'Certificate of insurance', { documentId: 'd1' });
    });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    loads[0].answer.resolve([]);
    await update(fixture);

    button(el, '+ ADD REQUIREMENT').click();
    await update(fixture);
    const options = Array.from(el.querySelectorAll('select[formControlName="documentId"] option')).map((o) => o.textContent?.trim());
    expect(options).toEqual(['None', 'Sample COI', 'Sample W-9']);
    setValue(el, 'input[formControlName="renewBy"]', '2027-04-30');
    setValue(el, 'select[formControlName="documentId"]', 'd1');
    setValue(el, 'textarea[formControlName="notes"]', ' Names Acme LLC ');
    (el.querySelector('form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    await update(fixture);

    expect(added).toEqual([{
      clientId: 'c1', entityId: 'b',
      body: { type: 'CertificateOfInsurance', name: null, renewBy: '2027-04-30', recurrence: 'Yearly', documentId: 'd1', notes: 'Names Acme LLC' },
    }]);
    expect(texts(el, 'requirements-notice')).toEqual(['Added Certificate of insurance.']);
    expect(loads.length).toBe(2);
  });

  it('needs a name for another kind of document before it saves', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    loads[0].answer.resolve([]);
    await update(fixture);
    button(el, '+ ADD REQUIREMENT').click();
    await update(fixture);
    setValue(el, 'select[formControlName="type"]', 'Other');
    (el.querySelector('form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    await update(fixture);
    expect(el.querySelector('[role="alert"]')?.textContent).toContain('Name the document the client asks for.');
    expect(api.calls.some((c) => c.fn === addClientRequirement)).toBe(false);
  });

  it('edits a requirement', async () => {
    const edits: unknown[] = [];
    api.on(updateClientRequirement, (p) => {
      edits.push(p);
      return requirement('r1', 'W-9', { type: 'W9' });
    });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    loads[0].answer.resolve([requirement('r1', 'Certificate of insurance')]);
    await update(fixture);
    button(el, 'Edit Certificate of insurance').click();
    await update(fixture);
    setValue(el, 'select[formControlName="type"]', 'W9');
    (el.querySelector('form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    await update(fixture);
    expect(edits).toEqual([{
      id: 'r1', entityId: 'b',
      body: { type: 'W9', name: null, renewBy: '2027-03-31', recurrence: 'Yearly', documentId: null, notes: null },
    }]);
    expect(texts(el, 'requirements-notice')).toEqual(['Saved W-9.']);
  });

  it('renews one period on, or to the date picked, and can link the new document', async () => {
    const renewals: { id: string; entityId: string; body: unknown }[] = [];
    api.on(renewClientRequirement, (p) => {
      renewals.push(p);
      return requirement('r1', 'Certificate of insurance', { renewBy: '2028-03-31' });
    });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    loads[0].answer.resolve([requirement('r1', 'Certificate of insurance')]);
    await update(fixture);

    button(el, 'Renewed Certificate of insurance').click();
    await update(fixture);
    const form = el.querySelector('form[aria-label="Renewed Certificate of insurance"]') as HTMLFormElement;
    expect((form.querySelector('input[type="date"]') as HTMLInputElement).value).toBe('2028-03-31');
    setValue(form, 'select[formControlName="documentId"]', 'd2');
    form.dispatchEvent(new Event('submit'));
    await update(fixture);
    // Left at the default, it is sent as "one period on", so the API keeps a month-end date at month end.
    expect(renewals[0]).toEqual({ id: 'r1', entityId: 'b', body: { nextRenewBy: null, documentId: 'd2' } });
    expect(texts(el, 'requirements-notice')).toEqual(['Certificate of insurance renewed: next due Mar 31, 2028.']);

    loads[1].answer.resolve([requirement('r1', 'Certificate of insurance', { renewBy: '2028-03-31' })]);
    await update(fixture);
    button(el, 'Renewed Certificate of insurance').click();
    await update(fixture);
    const again = el.querySelector('form[aria-label="Renewed Certificate of insurance"]') as HTMLFormElement;
    setValue(again, 'input[type="date"]', '2028-09-30');
    again.dispatchEvent(new Event('submit'));
    await update(fixture);
    expect(renewals[1].body).toEqual({ nextRenewBy: '2028-09-30', documentId: null });
  });

  it('prefills the renew form from the anchor day: anchored on the 31st and due Feb 28, next is Mar 31', async () => {
    const renewals: { id: string; entityId: string; body: unknown }[] = [];
    api.on(renewClientRequirement, (p) => {
      renewals.push(p);
      return requirement('r1', 'Certificate of insurance', { renewBy: '2027-03-31', recurrence: 'Monthly' });
    });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    loads[0].answer.resolve([requirement('r1', 'Certificate of insurance', { renewBy: '2027-02-28', recurrence: 'Monthly', anchorDay: 31 })]);
    await update(fixture);

    button(el, 'Renewed Certificate of insurance').click();
    await update(fixture);
    const form = el.querySelector('form[aria-label="Renewed Certificate of insurance"]') as HTMLFormElement;
    expect((form.querySelector('input[type="date"]') as HTMLInputElement).value).toBe('2027-03-31');
    form.dispatchEvent(new Event('submit'));
    await update(fixture);
    // Left at the default, it is sent as "one period on": the API keeps the anchor day too.
    expect(renewals[0].body).toEqual({ nextRenewBy: null, documentId: null });
  });

  it('asks before deleting, and shows a refusal', async () => {
    let fail = true;
    api.on(deleteClientRequirement, () => (fail ? Promise.reject({ error: { title: 'It changed at the same time. Reload it and try again.' } }) : null));
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    loads[0].answer.resolve([requirement('r1', 'Certificate of insurance')]);
    await update(fixture);

    button(el, 'Delete Certificate of insurance').click();
    await update(fixture);
    expect(el.textContent).toContain('Delete it?');
    button(el, 'Yes, delete').click();
    await update(fixture);
    expect(el.querySelector('[role="alert"]')?.textContent).toContain('It changed at the same time.');

    fail = false;
    button(el, 'Yes, delete').click();
    await update(fixture);
    expect(texts(el, 'requirements-notice')).toEqual(['Deleted Certificate of insurance.']);
    expect(el.textContent).not.toContain('Delete it?');
  });
});
