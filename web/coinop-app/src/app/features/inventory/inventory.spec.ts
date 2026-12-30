import { TestBed } from '@angular/core/testing';
import { Api } from '../../api/api';
import { deleteVaultDocument } from '../../api/fn/documents/delete-vault-document';
import { listVaultDocuments } from '../../api/fn/documents/list-vault-documents';
import { uploadVaultDocument } from '../../api/fn/documents/upload-vault-document';
import { uploadVaultDocumentVersion } from '../../api/fn/documents/upload-vault-document-version';
import { VaultDocumentResponse } from '../../api/models/vault-document-response';
import { SessionStore } from '../../core/session.store';
import { deferred, Deferred, FakeApi, settle } from '../../testing/fake-api';
import { expiryPill, expiryState, fileKind, MAX_VAULT_BYTES, precheckDocument, TYPE_LABEL, VAULT_TYPES } from './inventory';
import { InventoryPage } from './inventory.page';

describe('inventory helpers (#25)', () => {
  it('labels every type', () => {
    for (const t of VAULT_TYPES) expect(TYPE_LABEL[t]).toBeTruthy();
    expect(TYPE_LABEL.W9).toBe('W-9');
    expect(TYPE_LABEL.CertificateOfInsurance).toBe('Certificate of insurance');
  });

  it('names file kinds and passes others through', () => {
    expect(fileKind('application/pdf')).toBe('PDF');
    expect(fileKind('application/vnd.openxmlformats-officedocument.wordprocessingml.document')).toBe('Word');
    expect(fileKind('application/vnd.ms-excel')).toBe('Excel');
    expect(fileKind('image/webp')).toBe('image/webp');
  });

  it('refuses a missing, empty or too big file before uploading', () => {
    expect(precheckDocument(null)).toBe('Choose a file.');
    expect(precheckDocument({ size: 0 })).toBe('That file is empty.');
    expect(precheckDocument({ size: MAX_VAULT_BYTES + 1 })).toBe('The file is too big (25 MB at most).');
    expect(precheckDocument({ size: MAX_VAULT_BYTES })).toBeNull();
  });

  it('tells expired and soon-expiring documents apart', () => {
    expect(expiryState(null, '2026-12-29')).toBe('none');
    expect(expiryState('2026-12-28', '2026-12-29')).toBe('expired');
    expect(expiryState('2026-12-29', '2026-12-29')).toBe('soon');
    expect(expiryState('2027-01-28', '2026-12-29')).toBe('soon');
    expect(expiryState('2027-01-29', '2026-12-29')).toBe('ok');
    expect(expiryPill('expired')).toBe('pill-crit');
    expect(expiryPill('soon')).toBe('pill-warn');
    expect(expiryPill('ok')).toBe('pill-idle');
  });
});

const PERSONAL = { id: 'p', kind: 'Personal', name: 'Personal', playerLabel: 'P2' };
const BUSINESS = { id: 'b', kind: 'Business', name: 'Acme LLC', playerLabel: 'P1' };

function doc(entityId: string, id: string, title: string, version = 1): VaultDocumentResponse {
  const versions = Array.from({ length: version }, (_, i) => ({
    version: version - i,
    fileName: `${title} v${version - i}.pdf`,
    contentType: 'application/pdf',
    length: 1200,
    uploadedAt: '2026-12-20T10:00:00Z',
    fileUrl: `/api/documents/vault/${id}/file?entityId=${entityId}&version=${version - i}`,
  }));
  return {
    id,
    entityId,
    type: 'W9',
    title,
    expiresOn: null,
    createdAt: '2026-12-20T10:00:00Z',
    version,
    fileName: versions[0].fileName,
    contentType: 'application/pdf',
    length: 1200,
    versionUploadedAt: '2026-12-20T10:00:00Z',
    fileUrl: `/api/documents/vault/${id}/file?entityId=${entityId}`,
    versions,
  };
}

describe('InventoryPage', () => {
  let api: FakeApi;
  let lists: Map<string, Deferred<VaultDocumentResponse[]>[]>;
  let session: SessionStore;

  beforeEach(async () => {
    localStorage.clear();
    lists = new Map();
    api = new FakeApi().on(listVaultDocuments, (p) => {
      const d = deferred<VaultDocumentResponse[]>();
      lists.set(p.entityId, [...(lists.get(p.entityId) ?? []), d]);
      return d.promise;
    });
    await TestBed.configureTestingModule({
      imports: [InventoryPage],
      providers: [{ provide: Api, useValue: api }],
    }).compileComponents();
    session = TestBed.inject(SessionStore);
    session.me.set({ displayName: 'Owner', tenantId: 't', entities: [BUSINESS, PERSONAL] });
    session.selectPlayer(BUSINESS.id);
  });

  async function render() {
    const fixture = TestBed.createComponent(InventoryPage);
    fixture.detectChanges();
    await settle();
    return fixture;
  }

  const titles = (el: HTMLElement) => Array.from(el.querySelectorAll('[data-testid="vault-title"]')).map((t) => t.textContent?.trim());
  const latest = (entity: string) => lists.get(entity)!.at(-1)!;

  it('lists the selected player documents and keeps the newest player when an older answer comes late', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    const region = el.querySelector('section[aria-label="Documents"]')!;
    expect(region.getAttribute('aria-busy')).toBe('true');

    session.selectPlayer(PERSONAL.id);
    fixture.detectChanges();
    await settle();
    latest(PERSONAL.id).resolve([doc('p', 'd2', 'Sample passport')]);
    await settle();
    // The business list answers after the player changed: it is dropped.
    lists.get(BUSINESS.id)![0].resolve([doc('b', 'd1', 'Acme W-9')]);
    await settle();
    fixture.detectChanges();

    expect(titles(el)).toEqual(['Sample passport']);
    expect(region.getAttribute('aria-busy')).toBe('false');
    expect(el.querySelector('[data-testid="vault-count"]')?.textContent?.trim()).toBe('1');
  });

  it('clears the old player rows while the new list loads', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest(BUSINESS.id).resolve([doc('b', 'd1', 'Acme W-9')]);
    await settle();
    fixture.detectChanges();
    expect(titles(el)).toEqual(['Acme W-9']);

    session.selectPlayer(PERSONAL.id);
    fixture.detectChanges();
    await settle();
    fixture.detectChanges();

    expect(titles(el)).toEqual([]);
    expect(el.textContent).toContain('Loading…');
  });

  it('asks for a type before uploading, then sends the form and reloads', async () => {
    const uploads: unknown[] = [];
    api.on(uploadVaultDocument, (p) => {
      uploads.push(p);
      return doc('b', 'd9', 'Acme COI');
    });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest(BUSINESS.id).resolve([]);
    await settle();
    fixture.detectChanges();

    const submit = el.querySelector('form[aria-label="Upload a document"] button[type="submit"]') as HTMLButtonElement;
    submit.click();
    await settle();
    fixture.detectChanges();
    expect(el.querySelector('[role="alert"]')?.textContent?.trim()).toBe('Choose a document type.');
    expect(uploads.length).toBe(0);

    const select = el.querySelector('select') as HTMLSelectElement;
    select.value = 'CertificateOfInsurance';
    select.dispatchEvent(new Event('change'));
    const title = el.querySelector('input[formcontrolname="title"]') as HTMLInputElement;
    title.value = 'Acme COI';
    title.dispatchEvent(new Event('input'));
    const expires = el.querySelector('input[formcontrolname="expiresOn"]') as HTMLInputElement;
    expires.value = '2027-06-30';
    expires.dispatchEvent(new Event('input'));
    const file = new File(['%PDF-1.7'], 'coi.pdf', { type: 'application/pdf' });
    const input = el.querySelector('input[aria-label="Choose a document file"]') as HTMLInputElement;
    Object.defineProperty(input, 'files', { value: [file] });
    input.dispatchEvent(new Event('change'));

    submit.click();
    await settle();
    fixture.detectChanges();

    expect(uploads).toEqual([
      { entityId: 'b', body: { file, type: 'CertificateOfInsurance', title: 'Acme COI', expiresOn: '2027-06-30' } },
    ]);
    expect(el.querySelector('[data-testid="vault-uploaded"]')?.textContent?.trim()).toBe('Uploaded Acme COI');
    // The list is loaded again.
    expect(lists.get(BUSINESS.id)!.length).toBe(2);
  });

  it('uploads a new version in place and deletes only after the inline confirm', async () => {
    const versions: unknown[] = [];
    api.on(uploadVaultDocumentVersion, (p) => {
      versions.push(p);
      return doc('b', 'd1', 'Acme W-9', 2);
    });
    const deletes: unknown[] = [];
    api.on(deleteVaultDocument, (p) => {
      deletes.push(p);
      return undefined;
    });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest(BUSINESS.id).resolve([doc('b', 'd1', 'Acme W-9')]);
    await settle();
    fixture.detectChanges();

    (el.querySelector('button[aria-label="Upload a new version of Acme W-9"]') as HTMLButtonElement).click();
    fixture.detectChanges();
    const file = new File(['%PDF-1.7'], 'w9-2027.pdf', { type: 'application/pdf' });
    const input = el.querySelector('input[aria-label="New version file for Acme W-9"]') as HTMLInputElement;
    Object.defineProperty(input, 'files', { value: [file] });
    input.dispatchEvent(new Event('change'));
    (el.querySelector('form[aria-label="New version of Acme W-9"] button[type="submit"]') as HTMLButtonElement).click();
    await settle();
    fixture.detectChanges();

    expect(versions).toEqual([{ id: 'd1', entityId: 'b', body: { file, expiresOn: undefined } }]);
    expect(el.querySelector('[data-testid="vault-version"]')?.textContent).toContain('v2');
    expect(el.querySelector('button[aria-label="Versions of Acme W-9"]')).not.toBeNull();

    (el.querySelector('button[aria-label="Delete Acme W-9"]') as HTMLButtonElement).click();
    fixture.detectChanges();
    expect(deletes.length).toBe(0);
    const yes = Array.from(el.querySelectorAll('button')).find((b) => b.textContent?.trim() === 'Yes, delete')!;
    yes.click();
    await settle();
    fixture.detectChanges();

    expect(deletes).toEqual([{ id: 'd1', entityId: 'b' }]);
    expect(titles(el)).toEqual([]);
  });
});
