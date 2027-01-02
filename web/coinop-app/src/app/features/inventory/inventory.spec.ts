import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { Api } from '../../api/api';
import { createVaultShareLink } from '../../api/fn/documents/create-vault-share-link';
import { deleteVaultDocument } from '../../api/fn/documents/delete-vault-document';
import { listVaultAudit } from '../../api/fn/documents/list-vault-audit';
import { listVaultShareLinks } from '../../api/fn/documents/list-vault-share-links';
import { setVaultDocumentExpiry } from '../../api/fn/documents/set-vault-document-expiry';
import { revokeVaultShareLink } from '../../api/fn/documents/revoke-vault-share-link';
import { listVaultDocuments } from '../../api/fn/documents/list-vault-documents';
import { pinVaultPowerUp } from '../../api/fn/documents/pin-vault-power-up';
import { readVaultDocumentAgain } from '../../api/fn/documents/read-vault-document-again';
import { unpinVaultPowerUp } from '../../api/fn/documents/unpin-vault-power-up';
import { uploadVaultDocument } from '../../api/fn/documents/upload-vault-document';
import { uploadVaultDocumentVersion } from '../../api/fn/documents/upload-vault-document-version';
import { VaultAuditEntryResponse } from '../../api/models/vault-audit-entry-response';
import { VaultDocumentResponse } from '../../api/models/vault-document-response';
import { VaultShareLinkResponse } from '../../api/models/vault-share-link-response';
import { SessionStore } from '../../core/session.store';
import { deferred, Deferred, FakeApi, settle } from '../../testing/fake-api';
import {
  actorLabel,
  anyWaiting,
  applyPowerUps,
  AUDIT_LABEL,
  canReadAgain,
  confidenceLabel,
  filedSummary,
  formatIntakeValue,
  hasReading,
  intakeFieldLabel,
  intakeKindLabel,
  INTAKE_LABEL,
  INTAKE_MASKED_NOTE,
  intakePill,
  expiryCounts,
  expiryLabel,
  expiryPill,
  needsRefresh,
  fileKind,
  linkStatePill,
  MAX_VAULT_BYTES,
  powerUpsOf,
  precheckDocument,
  precheckLinkDays,
  ID_NUMBER_IN_TITLE,
  isIdType,
  looksLikeIdNumber,
  shareUrl,
  TYPE_LABEL,
  VAULT_TYPES,
  versionLabel,
} from './inventory';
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

});

describe('ID document helpers (#30)', () => {
  it('knows the ID types and labels the new ones', () => {
    expect(['Passport', 'DriversLicense', 'StateId', 'GovernmentId'].every((t) => isIdType(t as never))).toBe(true);
    expect(isIdType('License')).toBe(false);
    expect(isIdType('W9')).toBe(false);
    expect(isIdType('')).toBe(false);
    expect(TYPE_LABEL.StateId).toBe('State ID');
    expect(TYPE_LABEL.GovernmentId).toBe('Other government ID');
  });

  it('spots titles that look like they hold an ID number, but not dates', () => {
    for (const t of ['Passport 123456789', 'License 123-456-789', 'ID 123 45 6789', 'D1234567', 'Passport AB 12345']) expect(looksLikeIdNumber(t)).toBe(true);
    for (const t of ['Passport', "Owner's passport", 'Passport 2027', 'Renewed 2027-06-30', 'State ID 6/30/2027', 'Owner 12345', '', null])
      expect(looksLikeIdNumber(t)).toBe(false);
  });
});

describe('expiring item helpers (#29)', () => {
  it('flashes expiring documents, marks expired ones critical and leaves the rest alone', () => {
    expect(expiryPill('Expiring')).toBe('pill-warn pill-flash');
    expect(expiryPill('Expired')).toBe('pill-crit');
    expect(expiryPill('Current')).toBe('pill-idle');
    expect(needsRefresh('Expiring')).toBe(true);
    expect(needsRefresh('Expired')).toBe(true);
    expect(needsRefresh('Current')).toBe(false);
    expect(needsRefresh('None')).toBe(false);
  });

  it('says how long is left', () => {
    expect(expiryLabel('Expiring', 12)).toBe('expires in 12 days');
    expect(expiryLabel('Expiring', 1)).toBe('expires tomorrow');
    expect(expiryLabel('Expiring', 0)).toBe('expires today');
    expect(expiryLabel('Expiring', null)).toBe('expires soon');
    expect(expiryLabel('Expired', -3)).toBe('expired');
    expect(expiryLabel('Current', 90)).toBe('current');
    expect(expiryLabel('None', null)).toBe('no expiry');
  });

  it('counts expiring and expired documents', () => {
    expect(expiryCounts([{ expiry: 'Expiring' }, { expiry: 'Expired' }, { expiry: 'Expiring' }, { expiry: 'None' }, { expiry: 'Current' }])).toEqual({
      expiring: 2,
      expired: 1,
    });
    expect(expiryCounts([])).toEqual({ expiring: 0, expired: 0 });
  });
});

describe('share link and activity helpers (#26)', () => {
  it('takes 1 to 30 whole days', () => {
    expect(precheckLinkDays(7)).toBeNull();
    expect(precheckLinkDays(1)).toBeNull();
    expect(precheckLinkDays(30)).toBeNull();
    for (const bad of [0, 31, -1, 2.5, null, undefined, Number.NaN]) expect(precheckLinkDays(bad)).toBe('A link can last 1 to 30 days.');
  });

  it('puts the app origin in front of the link path', () => {
    expect(shareUrl('http://localhost:4310', '/api/documents/shared/abc')).toBe('http://localhost:4310/api/documents/shared/abc');
    expect(shareUrl('http://localhost:4310/', '/api/documents/shared/abc')).toBe('http://localhost:4310/api/documents/shared/abc');
  });

  it('labels states, actions, actors and versions', () => {
    expect(linkStatePill('Active')).toBe('pill-good');
    expect(linkStatePill('Revoked')).toBe('pill-crit');
    expect(linkStatePill('Expired')).toBe('pill-idle');
    expect(AUDIT_LABEL.Viewed).toBe('Downloaded');
    expect(AUDIT_LABEL.LinkOpened).toBe('Opened through a link');
    expect(actorLabel('link')).toBe('someone with the link');
    expect(actorLabel('owner')).toBe('owner');
    expect(versionLabel(null)).toBe('current version');
    expect(versionLabel(2)).toBe('v2');
  });
});

const PERSONAL = { id: 'p', kind: 'Personal', name: 'Personal', playerLabel: 'P2' };
const BUSINESS = { id: 'b', kind: 'Business', name: 'Acme LLC', playerLabel: 'P1' };

function doc(entityId: string, id: string, title: string, version = 1, powerUpPosition: number | null = null): VaultDocumentResponse {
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
    powerUpPosition,
    expiry: 'None',
    daysToExpiry: null,
    isIdDocument: false,
    holderLabel: null,
    intakeStatus: null,
    intakeNote: null,
    intakeKind: null,
    intakeKindConfidence: null,
    intakeFields: [],
    intakeDeadlines: [],
    documentDate: null,
  };
}

/** A personal ID document (#30): a passport unless another ID type is given. */
function idDoc(entityId: string, id: string, title: string, holderLabel: string | null = 'Owner'): VaultDocumentResponse {
  return { ...doc(entityId, id, title), type: 'Passport', isIdDocument: true, holderLabel };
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
      providers: [{ provide: Api, useValue: api }, provideRouter([])],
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

  it('a delete that answers after the player changed does not hide the new player list', async () => {
    const answer = deferred<void>();
    api.on(deleteVaultDocument, () => answer.promise);
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    latest(BUSINESS.id).resolve([doc('b', 'd1', 'Acme W-9')]);
    await settle();
    fixture.detectChanges();

    (el.querySelector('button[aria-label="Delete Acme W-9"]') as HTMLButtonElement).click();
    fixture.detectChanges();
    Array.from(el.querySelectorAll('button')).find((b) => b.textContent?.trim() === 'Yes, delete')!.click();
    await settle();

    session.selectPlayer(PERSONAL.id);
    fixture.detectChanges();
    await settle();
    answer.resolve();
    await settle();
    latest(PERSONAL.id).resolve([doc('p', 'd2', 'Sample passport')]);
    await settle();
    fixture.detectChanges();

    expect(titles(el)).toEqual(['Sample passport']);
    expect(el.querySelector('section[aria-label="Documents"]')!.getAttribute('aria-busy')).not.toBe('true');
  });
});

function link(id: string, state: VaultShareLinkResponse['state'] = 'Active'): VaultShareLinkResponse {
  return {
    id,
    version: null,
    createdAt: '2026-12-20T10:00:00Z',
    createdBy: 'owner',
    expiresAt: '2026-12-27T10:00:00Z',
    revokedAt: state === 'Revoked' ? '2026-12-21T10:00:00Z' : null,
    state,
    opens: 0,
    lastOpenedAt: null,
  };
}

function entry(id: string, action: VaultAuditEntryResponse['action'], actor = 'owner'): VaultAuditEntryResponse {
  return { id, action, at: '2026-12-20T10:00:00Z', actor, version: 1, linkId: null, packetId: null };
}

describe('InventoryPage details (#26)', () => {
  let api: FakeApi;
  let session: SessionStore;
  let linkLists: Map<string, Deferred<VaultShareLinkResponse[]>[]>;
  let audits: Map<string, Deferred<VaultAuditEntryResponse[]>[]>;

  beforeEach(async () => {
    localStorage.clear();
    linkLists = new Map();
    audits = new Map();
    api = new FakeApi()
      .on(listVaultDocuments, () => [doc('b', 'd1', 'Acme W-9', 2), doc('b', 'd2', 'Acme COI')])
      .on(listVaultShareLinks, (p) => {
        const d = deferred<VaultShareLinkResponse[]>();
        linkLists.set(p.id, [...(linkLists.get(p.id) ?? []), d]);
        return d.promise;
      })
      .on(listVaultAudit, (p) => {
        const d = deferred<VaultAuditEntryResponse[]>();
        audits.set(p.id, [...(audits.get(p.id) ?? []), d]);
        return d.promise;
      });
    await TestBed.configureTestingModule({
      imports: [InventoryPage],
      providers: [{ provide: Api, useValue: api }, provideRouter([])],
    }).compileComponents();
    session = TestBed.inject(SessionStore);
    session.me.set({ displayName: 'Owner', tenantId: 't', entities: [BUSINESS, PERSONAL] });
    session.selectPlayer(BUSINESS.id);
  });

  async function render() {
    const fixture = TestBed.createComponent(InventoryPage);
    fixture.detectChanges();
    await settle();
    fixture.detectChanges();
    return fixture;
  }

  async function step(fixture: { detectChanges(): void }) {
    await settle();
    fixture.detectChanges();
  }

  const button = (el: HTMLElement, label: string) => el.querySelector(`button[aria-label="${label}"]`) as HTMLButtonElement;
  const actions = (el: HTMLElement) => Array.from(el.querySelectorAll('[data-testid="vault-audit-action"]')).map((a) => a.textContent?.trim());

  it('opens the panel with the links and activity of that document, and drops a late answer for another one', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;

    button(el, 'Details of Acme W-9').click();
    await step(fixture);
    expect(el.querySelector('section[aria-label="Details of Acme W-9"]')?.getAttribute('aria-busy')).toBe('true');

    // Another document's panel opens before the first answers.
    button(el, 'Details of Acme COI').click();
    await step(fixture);
    linkLists.get('d2')![0].resolve([link('l2')]);
    audits.get('d2')![0].resolve([entry('a2', 'Uploaded')]);
    await step(fixture);
    linkLists.get('d1')![0].resolve([link('l1'), link('l0', 'Revoked')]);
    audits.get('d1')![0].resolve([entry('a1', 'LinkOpened', 'link'), entry('a0', 'Viewed')]);
    await step(fixture);

    expect(el.querySelector('section[aria-label="Details of Acme W-9"]')).toBeNull();
    const panel = el.querySelector('section[aria-label="Details of Acme COI"]')!;
    expect(panel.getAttribute('aria-busy')).toBe('false');
    expect(panel.querySelectorAll('[data-testid="vault-link"]').length).toBe(1);
    expect(actions(el)).toEqual(['Uploaded']);
  });

  it('makes a link for the current version for 7 days and shows its full address once', async () => {
    const creates: unknown[] = [];
    api.on(createVaultShareLink, (p) => {
      creates.push(p);
      return { link: link('l9'), url: '/api/documents/shared/tok_en-123' };
    });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    button(el, 'Details of Acme W-9').click();
    await step(fixture);
    linkLists.get('d1')![0].resolve([]);
    audits.get('d1')![0].resolve([entry('a0', 'Uploaded')]);
    await step(fixture);

    (el.querySelector('form[aria-label="Share Acme W-9"] button[type="submit"]') as HTMLButtonElement).click();
    await step(fixture);

    expect(creates).toEqual([{ id: 'd1', entityId: 'b', body: { version: null, days: 7 } }]);
    const url = el.querySelector('[data-testid="vault-link-url"]') as HTMLInputElement;
    expect(url.value).toBe(`${window.location.origin}/api/documents/shared/tok_en-123`);
    // The panel reloads to show the new link and its log entry.
    expect(linkLists.get('d1')!.length).toBe(2);

    // A pinned version and a bad lifetime.
    const days = el.querySelector('form[aria-label="Share Acme W-9"] input[type="number"]') as HTMLInputElement;
    days.value = '45';
    days.dispatchEvent(new Event('input'));
    (el.querySelector('form[aria-label="Share Acme W-9"] button[type="submit"]') as HTMLButtonElement).click();
    await step(fixture);
    expect(el.querySelector('section[aria-label="Details of Acme W-9"] [role="alert"]')?.textContent?.trim()).toBe('A link can last 1 to 30 days.');
    expect(creates.length).toBe(1);

    const select = el.querySelector('form[aria-label="Share Acme W-9"] select') as HTMLSelectElement;
    select.value = '1';
    select.dispatchEvent(new Event('change'));
    days.value = '3';
    days.dispatchEvent(new Event('input'));
    (el.querySelector('form[aria-label="Share Acme W-9"] button[type="submit"]') as HTMLButtonElement).click();
    await step(fixture);
    expect(creates[1]).toEqual({ id: 'd1', entityId: 'b', body: { version: 1, days: 3 } });
  });

  it('revokes a link only after the inline confirm', async () => {
    const revokes: unknown[] = [];
    api.on(revokeVaultShareLink, (p) => {
      revokes.push(p);
      return undefined;
    });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    button(el, 'Details of Acme W-9').click();
    await step(fixture);
    linkLists.get('d1')![0].resolve([link('l1')]);
    audits.get('d1')![0].resolve([]);
    await step(fixture);

    button(el, 'Revoke link').click();
    fixture.detectChanges();
    expect(revokes.length).toBe(0);
    Array.from(el.querySelectorAll('button')).find((b) => b.textContent?.trim() === 'Yes, revoke')!.click();
    await step(fixture);

    expect(revokes).toEqual([{ id: 'd1', linkId: 'l1', entityId: 'b' }]);
    linkLists.get('d1')![1].resolve([link('l1', 'Revoked')]);
    audits.get('d1')![1].resolve([entry('a3', 'LinkRevoked')]);
    await step(fixture);
    expect(el.querySelector('[data-testid="vault-link-state"]')?.textContent?.trim()).toBe('revoked');
    expect(button(el, 'Revoke link')).toBeNull();
    expect(actions(el)).toEqual(['Link revoked']);
  });

  it('closes the panel when the player changes', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    button(el, 'Details of Acme W-9').click();
    await step(fixture);
    expect(el.querySelector('section[aria-label="Details of Acme W-9"]')).not.toBeNull();

    session.selectPlayer(PERSONAL.id);
    await step(fixture);
    expect(el.querySelector('section[aria-label^="Details of"]')).toBeNull();
  });
});

describe('power-up helpers (#27)', () => {
  const d = (id: string, powerUpPosition: number | null) => ({ id, powerUpPosition });

  it('lists the pinned documents in their order', () => {
    expect(powerUpsOf([d('a', null), d('b', 2), d('c', 0), d('e', 5)]).map((x) => x.id)).toEqual(['c', 'b', 'e']);
    expect(powerUpsOf([d('a', null)])).toEqual([]);
  });

  it('takes the places the API gave back and leaves unchanged documents as they were', () => {
    const a = d('a', 0);
    const list = [a, d('b', null), d('c', 1)];
    const next = applyPowerUps(list, [{ id: 'a' }, { id: 'b' }]);
    expect(next.map((x) => x.powerUpPosition)).toEqual([0, 1, null]);
    expect(next[0]).toBe(a);
    expect(applyPowerUps(list, []).map((x) => x.powerUpPosition)).toEqual([null, null, null]);
  });
});

describe('InventoryPage power-ups (#27)', () => {
  let api: FakeApi;
  let session: SessionStore;
  let writes: string[];

  beforeEach(async () => {
    localStorage.clear();
    writes = [];
    Object.defineProperty(navigator, 'clipboard', {
      configurable: true,
      value: { writeText: (text: string) => (writes.push(text), Promise.resolve()) },
    });
    api = new FakeApi().on(listVaultDocuments, (p) =>
      p.entityId === 'b'
        ? [doc('b', 'd1', 'Acme W-9', 1, 1), doc('b', 'd2', 'Acme COI', 1, 0), doc('b', 'd3', 'Acme agreement')]
        : [doc('p', 'd4', 'Sample license')],
    );
    await TestBed.configureTestingModule({
      imports: [InventoryPage],
      providers: [{ provide: Api, useValue: api }, provideRouter([])],
    }).compileComponents();
    session = TestBed.inject(SessionStore);
    session.me.set({ displayName: 'Owner', tenantId: 't', entities: [BUSINESS, PERSONAL] });
    session.selectPlayer(BUSINESS.id);
  });

  async function render() {
    const fixture = TestBed.createComponent(InventoryPage);
    fixture.detectChanges();
    await settle();
    fixture.detectChanges();
    return fixture;
  }

  async function step(fixture: { detectChanges(): void }) {
    await settle();
    fixture.detectChanges();
  }

  const button = (el: HTMLElement, label: string) => el.querySelector(`button[aria-label="${label}"]`) as HTMLButtonElement;
  const strip = (el: HTMLElement) =>
    Array.from(el.querySelectorAll('[data-testid="power-up-title"]')).map((t) => t.textContent?.trim());

  it('shows the pinned documents in order and pins one from the list', async () => {
    const pins: unknown[] = [];
    api.on(pinVaultPowerUp, (p) => {
      pins.push(p);
      return [doc('b', 'd2', 'Acme COI', 1, 0), doc('b', 'd1', 'Acme W-9', 1, 1), doc('b', 'd3', 'Acme agreement', 1, 2)];
    });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    expect(strip(el)).toEqual(['Acme COI', 'Acme W-9']);
    expect(el.querySelectorAll('[data-testid="vault-power-up"]').length).toBe(2);
    expect(button(el, 'Move Acme COI earlier').disabled).toBe(true);
    expect(button(el, 'Move Acme W-9 later').disabled).toBe(true);

    button(el, 'Pin Acme agreement').click();
    await step(fixture);

    expect(pins).toEqual([{ id: 'd3', entityId: 'b', body: { position: null } }]);
    expect(strip(el)).toEqual(['Acme COI', 'Acme W-9', 'Acme agreement']);
    expect(button(el, 'Unpin Acme agreement')).not.toBeNull();
  });

  it('moves a power-up by its place in the strip and unpins one', async () => {
    const pins: unknown[] = [];
    api
      .on(pinVaultPowerUp, (p) => {
        pins.push(p);
        return [doc('b', 'd1', 'Acme W-9', 1, 0), doc('b', 'd2', 'Acme COI', 1, 1)];
      })
      .on(unpinVaultPowerUp, () => [doc('b', 'd1', 'Acme W-9', 1, 0)]);
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;

    button(el, 'Move Acme W-9 earlier').click();
    await step(fixture);
    expect(pins).toEqual([{ id: 'd1', entityId: 'b', body: { position: 0 } }]);
    expect(strip(el)).toEqual(['Acme W-9', 'Acme COI']);

    button(el, 'Unpin Acme COI').click();
    await step(fixture);
    expect(strip(el)).toEqual(['Acme W-9']);
    expect(button(el, 'Pin Acme COI')).not.toBeNull();
  });

  it('makes a 7-day link for the current version in one click and copies it', async () => {
    const creates: unknown[] = [];
    api.on(createVaultShareLink, (p) => {
      creates.push(p);
      return { link: link('l1'), url: '/api/documents/shared/tok_en-1' };
    });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;

    button(el, 'Copy share link of Acme W-9').click();
    await step(fixture);

    const url = `${window.location.origin}/api/documents/shared/tok_en-1`;
    expect(creates).toEqual([{ id: 'd1', entityId: 'b', body: { version: null, days: 7 } }]);
    expect(writes).toEqual([url]);
    expect(el.querySelector('[data-testid="power-up-link-status"]')?.textContent?.trim()).toBe('Link copied. It lasts 7 days.');
    expect((el.querySelector('[data-testid="power-up-link-url"]') as HTMLInputElement).value).toBe(url);
  });

  it('shows the link to copy by hand when the clipboard refuses', async () => {
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText: () => Promise.reject(new Error('no')) } });
    api.on(createVaultShareLink, () => ({ link: link('l1'), url: '/api/documents/shared/tok_en-2' }));
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;

    button(el, 'Copy share link of Acme COI').click();
    await step(fixture);

    expect(el.querySelector('[data-testid="power-up-link-status"]')?.textContent).toContain('Could not copy it');
    expect((el.querySelector('[data-testid="power-up-link-url"]') as HTMLInputElement).value).toContain('tok_en-2');
  });

  it('shows why a pin was refused', async () => {
    api.on(pinVaultPowerUp, () => Promise.reject({ error: { title: 'There are already 12 power-ups. Unpin one first.' } }));
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;

    button(el, 'Pin Acme agreement').click();
    await step(fixture);

    expect(el.querySelector('section[aria-label="Power-ups"] [role="alert"]')?.textContent?.trim()).toBe(
      'There are already 12 power-ups. Unpin one first.',
    );
    expect(strip(el)).toEqual(['Acme COI', 'Acme W-9']);
  });

  it('drops a pin answer that comes after the player changed', async () => {
    const answer = deferred<VaultDocumentResponse[]>();
    api.on(pinVaultPowerUp, () => answer.promise);
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;

    button(el, 'Pin Acme agreement').click();
    await step(fixture);
    session.selectPlayer(PERSONAL.id);
    await step(fixture);
    answer.resolve([doc('b', 'd3', 'Acme agreement', 1, 0)]);
    await step(fixture);

    expect(titles(el)).toEqual(['Sample license']);
    expect(strip(el)).toEqual([]);
    expect(el.querySelector('section[aria-label="Power-ups"]')?.textContent).toContain('Nothing pinned yet.');
  });
});

const titles = (el: HTMLElement) => Array.from(el.querySelectorAll('[data-testid="vault-title"]')).map((t) => t.textContent?.trim());

describe('InventoryPage expiring items (#29)', () => {
  let api: FakeApi;
  let expiries: unknown[];

  const expiring = { ...doc('b', 'd1', 'Acme insurance', 1, 0), type: 'CertificateOfInsurance' as const, expiresOn: '2027-01-10', expiry: 'Expiring' as const, daysToExpiry: 11 };
  const expired = { ...doc('b', 'd2', 'Acme license', 1), type: 'License' as const, expiresOn: '2026-12-01', expiry: 'Expired' as const, daysToExpiry: -29 };
  const current = { ...doc('b', 'd3', 'Acme W-9', 1), expiresOn: '2028-01-01', expiry: 'Current' as const, daysToExpiry: 367 };

  beforeEach(async () => {
    localStorage.clear();
    expiries = [];
    api = new FakeApi()
      .on(listVaultDocuments, () => [expiring, expired, current])
      .on(setVaultDocumentExpiry, (p) => {
        expiries.push(p);
        const id = (p as { id: string }).id;
        const body = (p as { body: { expiresOn: string | null } }).body;
        const base = [expiring, expired, current].find((d) => d.id === id)!;
        return { ...base, expiresOn: body.expiresOn, expiry: body.expiresOn ? 'Current' : 'None', daysToExpiry: body.expiresOn ? 200 : null };
      });
    await TestBed.configureTestingModule({
      imports: [InventoryPage],
      providers: [{ provide: Api, useValue: api }, provideRouter([])],
    }).compileComponents();
    const session = TestBed.inject(SessionStore);
    session.me.set({ displayName: 'Owner', tenantId: 't', entities: [BUSINESS, PERSONAL] });
    session.selectPlayer(BUSINESS.id);
  });

  async function render() {
    const fixture = TestBed.createComponent(InventoryPage);
    fixture.detectChanges();
    await settle();
    fixture.detectChanges();
    return fixture;
  }

  const row = (el: HTMLElement, title: string) => el.querySelector(`tr[aria-label="${title}"]`) as HTMLElement;
  const badge = (el: HTMLElement, title: string) => row(el, title).querySelector('[data-testid="vault-expiry-state"]');

  it('flashes the expiring ones in the list and the strip, and marks expired ones critical', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;

    const soon = badge(el, 'Acme insurance')!;
    expect(soon.textContent?.trim()).toBe('expires in 11 days');
    expect(soon.classList).toContain('pill-flash');
    expect(soon.classList).toContain('pill-warn');
    const gone = badge(el, 'Acme license')!;
    expect(gone.textContent?.trim()).toBe('expired');
    expect(gone.classList).toContain('pill-crit');
    expect(gone.classList).not.toContain('pill-flash');
    expect(badge(el, 'Acme W-9')).toBeNull();

    const strip = el.querySelector('[data-testid="power-up-expiry"]')!;
    expect(strip.textContent?.trim()).toBe('expires in 11 days');
    expect(strip.classList).toContain('pill-flash');
    expect(el.querySelector('[data-testid="vault-expiry-tally"]')?.textContent?.replace(/\s+/g, ' ').trim()).toBe('1 expiring, 1 expired');
  });

  it('refreshes a document with a new expiry date, and the flashing stops', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;

    (el.querySelector('button[aria-label="Change the expiry date of Acme insurance"]') as HTMLButtonElement).click();
    fixture.detectChanges();
    const input = el.querySelector('input[aria-label="New expiry date for Acme insurance"]') as HTMLInputElement;
    expect(input.value).toBe('2027-01-10');
    input.value = '2028-01-10';
    input.dispatchEvent(new Event('input'));
    (el.querySelector('form[aria-label="Expiry date of Acme insurance"] button[type="submit"]') as HTMLButtonElement).click();
    await settle();
    fixture.detectChanges();

    expect(expiries).toEqual([{ id: 'd1', entityId: 'b', body: { expiresOn: '2028-01-10' } }]);
    expect(badge(el, 'Acme insurance')).toBeNull();
    expect(el.querySelector('[data-testid="power-up-expiry"]')).toBeNull();
    expect(el.querySelector('form[aria-label="Expiry date of Acme insurance"]')).toBeNull();
    expect(el.querySelector('[data-testid="vault-expiry-tally"]')?.textContent?.replace(/\s+/g, ' ').trim()).toBe('0 expiring, 1 expired');
  });

  it('clears the date of one that no longer expires', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;

    (el.querySelector('button[aria-label="Change the expiry date of Acme license"]') as HTMLButtonElement).click();
    fixture.detectChanges();
    const clear = Array.from(el.querySelectorAll('button')).find((b) => b.textContent?.trim() === 'It does not expire')!;
    clear.click();
    await settle();
    fixture.detectChanges();

    expect(expiries).toEqual([{ id: 'd2', entityId: 'b', body: { expiresOn: null } }]);
    expect(row(el, 'Acme license').querySelector('[data-testid="vault-expiry"]')?.textContent?.trim()).toBe('—');
    expect(el.querySelector('[data-testid="vault-expiry-tally"]')?.textContent?.replace(/\s+/g, ' ').trim()).toBe('1 expiring, 0 expired');
  });
});

describe('InventoryPage ID documents (#30)', () => {
  let api: FakeApi;
  let session: SessionStore;

  beforeEach(async () => {
    localStorage.clear();
    api = new FakeApi()
      .on(listVaultDocuments, () => [idDoc('p', 'd1', 'Passport'), doc('p', 'd2', 'Sample W-9')])
      .on(listVaultShareLinks, () => [])
      .on(listVaultAudit, () => []);
    await TestBed.configureTestingModule({
      imports: [InventoryPage],
      providers: [{ provide: Api, useValue: api }, provideRouter([])],
    }).compileComponents();
    session = TestBed.inject(SessionStore);
    session.me.set({ displayName: 'Owner', tenantId: 't', entities: [BUSINESS, PERSONAL] });
    session.selectPlayer(PERSONAL.id);
  });

  async function render() {
    const fixture = TestBed.createComponent(InventoryPage);
    fixture.detectChanges();
    await settle();
    fixture.detectChanges();
    return fixture;
  }

  async function step(fixture: { detectChanges(): void }) {
    await settle();
    fixture.detectChanges();
  }

  function fill(el: HTMLElement, name: string, value: string) {
    const input = el.querySelector(`[formcontrolname="${name}"]`) as HTMLInputElement | HTMLSelectElement;
    input.value = value;
    input.dispatchEvent(new Event(input instanceof HTMLSelectElement ? 'change' : 'input'));
  }

  it('shows the note and the holder only for ID types, and refuses a number in the title', async () => {
    const uploads: unknown[] = [];
    api.on(uploadVaultDocument, (p) => {
      uploads.push(p);
      return idDoc('p', 'd9', 'Owner passport');
    });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    expect(el.querySelector('[data-testid="vault-id-note"]')).toBeNull();

    fill(el, 'type', 'W9');
    await step(fixture);
    expect(el.querySelector('[data-testid="vault-id-note"]')).toBeNull();
    expect(el.querySelector('[formcontrolname="holderLabel"]')).toBeNull();

    fill(el, 'type', 'Passport');
    await step(fixture);
    expect(el.querySelector('[data-testid="vault-id-note"]')?.textContent).toContain('only the file, its title, the holder and the expiry date are kept');

    fill(el, 'title', 'Passport 123456789');
    fill(el, 'holderLabel', 'Owner');
    const file = new File(['%PDF-1.7'], 'scan.pdf', { type: 'application/pdf' });
    const input = el.querySelector('input[aria-label="Choose a document file"]') as HTMLInputElement;
    Object.defineProperty(input, 'files', { value: [file] });
    input.dispatchEvent(new Event('change'));
    const submit = el.querySelector('form[aria-label="Upload a document"] button[type="submit"]') as HTMLButtonElement;
    submit.click();
    await step(fixture);
    expect(el.querySelector('form[aria-label="Upload a document"] [role="alert"]')?.textContent?.trim()).toBe(ID_NUMBER_IN_TITLE);
    expect(uploads.length).toBe(0);

    fill(el, 'title', 'Owner passport');
    submit.click();
    await step(fixture);
    expect(uploads).toEqual([{ entityId: 'p', body: { file, type: 'Passport', title: 'Owner passport', holderLabel: 'Owner' } }]);
  });

  it('marks ID documents, shows the holder and offers no pin for them', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;

    expect(el.querySelectorAll('[data-testid="vault-id"]').length).toBe(1);
    expect(el.querySelector('[data-testid="vault-holder"]')?.textContent?.trim()).toBe('Holder: Owner');
    expect(el.querySelector('button[aria-label="Pin Passport"]')).toBeNull();
    expect(el.querySelector('button[aria-label="Pin Sample W-9"]')).not.toBeNull();
  });

  it('shares an ID document only after "Yes, share this ID", for 24 hours', async () => {
    const creates: unknown[] = [];
    api.on(createVaultShareLink, (p) => {
      creates.push(p);
      return { link: link('l9'), url: '/api/documents/shared/tok_en-id' };
    });
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;
    (el.querySelector('button[aria-label="Details of Passport"]') as HTMLButtonElement).click();
    await step(fixture);

    const form = el.querySelector('form[aria-label="Share Passport"]')!;
    expect(form.querySelector('input[type="number"]')).toBeNull();
    expect(form.textContent).toContain('24 hours');
    (form.querySelector('button[type="submit"]') as HTMLButtonElement).click();
    await step(fixture);
    expect(el.querySelector('section[aria-label="Details of Passport"] [role="alert"]')?.textContent).toContain('Yes, share this ID');
    expect(creates.length).toBe(0);

    const yes = form.querySelector('[data-testid="vault-share-id-confirm"]') as HTMLInputElement;
    yes.checked = true;
    yes.dispatchEvent(new Event('change'));
    await step(fixture);
    (form.querySelector('button[type="submit"]') as HTMLButtonElement).click();
    await step(fixture);
    expect(creates).toEqual([{ id: 'd1', entityId: 'p', body: { version: null, days: 1, shareIdDocument: true } }]);
    expect((el.querySelector('[data-testid="vault-link-url"]') as HTMLInputElement).value).toContain('/api/documents/shared/tok_en-id');
    // The yes is for one link: the next one asks again.
    expect((el.querySelector('[data-testid="vault-share-id-confirm"]') as HTMLInputElement).checked).toBe(false);
  });
});

describe('intake helpers (#47)', () => {
  it('labels every status and colours the ones that want attention', () => {
    expect(INTAKE_LABEL.Waiting).toBe('Waiting to be read');
    expect(INTAKE_LABEL.NeedsReview).toBe('Read - needs review');
    expect(INTAKE_LABEL.CouldNotRead).toBe("Couldn't read");
    expect(INTAKE_LABEL.Skipped).toBe('Skipped (personal ID)');
    expect(intakePill('NeedsReview')).toBe('pill-warn');
    expect(intakePill('CouldNotRead')).toBe('pill-crit');
    expect(intakePill('Filed')).toBe('pill-good');
    expect(intakePill('Waiting')).toBe('pill-idle');
  });

  it('looks again only while a document waits, and never reads a personal ID again', () => {
    expect(anyWaiting([{ intakeStatus: 'CouldNotRead' }, { intakeStatus: null }])).toBe(false);
    expect(anyWaiting([{ intakeStatus: 'NeedsReview' }, { intakeStatus: 'Waiting' }])).toBe(true);
    expect(canReadAgain({ isIdDocument: false })).toBe(true);
    expect(canReadAgain({ isIdDocument: true })).toBe(false);
  });
});

describe('InventoryPage intake (#47)', () => {
  let api: FakeApi;
  let sent: unknown[];

  const unread = { ...doc('b', 'd1', 'Sample W-9'), intakeStatus: 'CouldNotRead' as const, intakeNote: 'Automatic reading of documents is not set up yet.' };
  const passport = { ...idDoc('b', 'd2', 'Owner passport'), intakeStatus: 'Skipped' as const };
  const old = doc('b', 'd3', 'Older contract');

  beforeEach(async () => {
    localStorage.clear();
    sent = [];
    api = new FakeApi()
      .on(listVaultDocuments, () => [unread, passport, old])
      .on(readVaultDocumentAgain, (p) => {
        sent.push(p);
        return { ...unread, intakeStatus: 'Waiting', intakeNote: null };
      });
    await TestBed.configureTestingModule({
      imports: [InventoryPage],
      providers: [{ provide: Api, useValue: api }, provideRouter([])],
    }).compileComponents();
    const session = TestBed.inject(SessionStore);
    session.me.set({ displayName: 'Owner', tenantId: 't', entities: [BUSINESS, PERSONAL] });
    session.selectPlayer(BUSINESS.id);
  });

  async function render() {
    const fixture = TestBed.createComponent(InventoryPage);
    fixture.detectChanges();
    await settle();
    fixture.detectChanges();
    return fixture;
  }

  const row = (el: HTMLElement, title: string) => el.querySelector(`tr[aria-label="${title}"]`) as HTMLElement;
  const pill = (el: HTMLElement, title: string) => row(el, title).querySelector('[data-testid="vault-intake"]');

  it('shows each document intake status as a pill, with the reason nothing was read', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;

    expect(pill(el, 'Sample W-9')?.textContent?.trim()).toBe("Couldn't read");
    expect(pill(el, 'Sample W-9')?.classList).toContain('pill-crit');
    expect(row(el, 'Sample W-9').querySelector('[data-testid="vault-intake-note"]')?.textContent?.trim()).toBe(
      'Automatic reading of documents is not set up yet.',
    );
    expect(pill(el, 'Owner passport')?.textContent?.trim()).toBe('Skipped (personal ID)');
    // Uploaded before intake: no pill.
    expect(pill(el, 'Older contract')).toBeNull();
    fixture.destroy();
  });

  it('reads a document again, but offers no Read again for a personal ID', async () => {
    const fixture = await render();
    const el = fixture.nativeElement as HTMLElement;

    expect(el.querySelector('button[aria-label="Read Owner passport again"]')).toBeNull();
    (el.querySelector('button[aria-label="Read Sample W-9 again"]') as HTMLButtonElement).click();
    await settle();
    fixture.detectChanges();

    expect(sent).toEqual([{ id: 'd1', entityId: 'b' }]);
    expect(pill(el, 'Sample W-9')?.textContent?.trim()).toBe('Waiting to be read');
    expect(row(el, 'Sample W-9').querySelector('[data-testid="vault-intake-note"]')).toBeNull();
    // Destroying the page stops looking again for the answer.
    fixture.destroy();
  });
});

describe('InventoryPage changes while a document is read (#47)', () => {
  afterEach(() => vi.useRealTimers());

  it('a look again that was on its way when a pin landed does not undo the pin, and looking again goes on', async () => {
    const waiting: VaultDocumentResponse = { ...doc('b', 'd1', 'Sample COI'), intakeStatus: 'Waiting' };
    const looks: Deferred<VaultDocumentResponse[]>[] = [];
    let calls = 0;
    const api = new FakeApi()
      .on(listVaultDocuments, () => {
        calls++;
        if (calls === 1) return [waiting];
        const d = deferred<VaultDocumentResponse[]>();
        looks.push(d);
        return d.promise;
      })
      .on(pinVaultPowerUp, () => [{ ...waiting, powerUpPosition: 0 }]);
    await TestBed.configureTestingModule({
      imports: [InventoryPage],
      providers: [{ provide: Api, useValue: api }, provideRouter([])],
    }).compileComponents();
    const session = TestBed.inject(SessionStore);
    session.me.set({ displayName: 'Owner', tenantId: 't', entities: [BUSINESS, PERSONAL] });
    session.selectPlayer(BUSINESS.id);
    vi.useFakeTimers();
    const fixture = TestBed.createComponent(InventoryPage);
    const el = fixture.nativeElement as HTMLElement;
    const step = async (ms = 0) => {
      await vi.advanceTimersByTimeAsync(ms);
      fixture.detectChanges();
    };
    const strip = () => Array.from(el.querySelectorAll('[data-testid="power-up-title"]')).map((t) => t.textContent?.trim());
    fixture.detectChanges();
    await step();

    // The page looks again while the document waits; that answer is still on its way when Pin is clicked.
    await step(3000);
    expect(calls).toBe(2);
    (el.querySelector('button[aria-label="Pin Sample COI"]') as HTMLButtonElement).click();
    await step();
    expect(strip()).toEqual(['Sample COI']);

    // It comes back with the list from before the pin: dropped.
    looks[0].resolve([waiting]);
    await step();
    expect(strip()).toEqual(['Sample COI']);

    // Still waiting, so the page looks again.
    await step(3000);
    expect(calls).toBe(3);
    looks[1].resolve([{ ...waiting, powerUpPosition: 0, intakeStatus: 'NeedsReview' }]);
    await step();
    expect(strip()).toEqual(['Sample COI']);
    fixture.destroy();
  });
});

describe('filed document summary (#54)', () => {
  const f = (name: string, value: string) => ({ name, value });
  it('shows the date on a filed document and the first amount read', () => {
    expect(filedSummary({ intakeStatus: 'Filed', documentDate: '2027-01-05', intakeFields: [f('merchant', 'Sample Cafe'), f('totalCents', '1250')] })).toBe(
      'Dated Jan 5, 2027 · Total $12.50',
    );
    expect(filedSummary({ intakeStatus: 'Filed', documentDate: null, intakeFields: [f('closingBalanceCents', '883125')] })).toBe('Ending balance $8,831.25');
    expect(filedSummary({ intakeStatus: 'Filed', documentDate: '2027-01-05', intakeFields: [] })).toBe('Dated Jan 5, 2027');
  });

  it('shows nothing for a document not filed, and never a masked amount', () => {
    expect(filedSummary({ intakeStatus: 'NeedsReview', documentDate: '2027-01-05', intakeFields: [f('totalCents', '1250')] })).toBe('');
    expect(filedSummary({ intakeStatus: null, documentDate: '2027-01-05', intakeFields: [] })).toBe('');
    expect(filedSummary({ intakeStatus: 'Filed', documentDate: null, intakeFields: [f('amountCents', '••0000')] })).toBe('');
  });
});

describe('reading helpers (#48)', () => {
  it('shows amounts as money, dates as days and a tax ID as its last four only', () => {
    expect(formatIntakeValue('amountCents', '250000')).toBe('$2,500.00');
    expect(formatIntakeValue('endDate', '2027-12-31')).toBe('Dec 31, 2027');
    expect(formatIntakeValue('date', '2027-01-05')).toBe('Jan 5, 2027');
    expect(formatIntakeValue('tinLastFour', '1234')).toBe('ending 1234');
    expect(formatIntakeValue('taxClassification', 'LimitedLiabilityCompany')).toBe('LLC');
    expect(formatIntakeValue('invoiceCadence', 'BiWeekly')).toBe('Every two weeks');
    // Masked text stays as it came.
    expect(formatIntakeValue('amountCents', '••0000')).toBe('••0000');
    expect(formatIntakeValue('closingBalanceCents', '883125')).toBe('$8,831.25');
    expect(formatIntakeValue('periodEnd', '2026-12-31')).toBe('Dec 31, 2026');
    expect(intakeFieldLabel('closingBalanceCents')).toBe('Ending balance');
    expect(intakeFieldLabel('clientName')).toBe('Client');
    expect(intakeFieldLabel('somethingNew')).toBe('somethingNew');
    expect(intakeKindLabel('CertificateOfInsurance')).toBe('Certificate of insurance');
    expect(intakeKindLabel('Recipe')).toBe('Recipe');
    expect(confidenceLabel(0.856)).toBe('86% sure');
    expect(confidenceLabel(7)).toBe('100% sure');
  });

  it('has a reading only for a document that was read', () => {
    expect(hasReading({ intakeStatus: 'NeedsReview', intakeKind: 'Contract', intakeFields: [] })).toBe(true);
    expect(hasReading({ intakeStatus: 'Skipped', intakeKind: 'Contract', intakeFields: [{}] })).toBe(false);
    expect(hasReading({ intakeStatus: 'NeedsReview', intakeKind: null, intakeFields: [] })).toBe(false);
  });
});

describe('InventoryPage what was read (#48)', () => {
  const contract: VaultDocumentResponse = {
    ...doc('b', 'd1', 'Sample contract'),
    type: 'Contract',
    intakeStatus: 'NeedsReview',
    intakeKind: 'Contract',
    intakeKindConfidence: 0.9,
    intakeFields: [
      { name: 'clientName', value: 'Sample Client', confidence: 0.95 },
      { name: 'amountCents', value: '250000', confidence: 0.8 },
      { name: 'endDate', value: '2027-12-31', confidence: 0.9 },
    ],
    intakeDeadlines: [{ id: 's1', title: 'Contract ends: Sample contract', dueOn: '2027-12-31', reason: "The contract's end date.", kind: 'Renewal' }],
  };
  const unread = { ...doc('b', 'd2', 'Sample scan'), intakeStatus: 'Skipped' as const, intakeNote: 'This looks like a personal ID.' };

  beforeEach(async () => {
    localStorage.clear();
    const api = new FakeApi().on(listVaultDocuments, () => [contract, unread]);
    await TestBed.configureTestingModule({
      imports: [InventoryPage],
      providers: [{ provide: Api, useValue: api }, provideRouter([])],
    }).compileComponents();
    const session = TestBed.inject(SessionStore);
    session.me.set({ displayName: 'Owner', tenantId: 't', entities: [BUSINESS, PERSONAL] });
    session.selectPlayer(BUSINESS.id);
  });

  it('names the kind and shows the fields and suggested deadlines on asking', async () => {
    const fixture = TestBed.createComponent(InventoryPage);
    fixture.detectChanges();
    await settle();
    fixture.detectChanges();
    const el = fixture.nativeElement as HTMLElement;
    const row = el.querySelector('tr[aria-label="Sample contract"]') as HTMLElement;

    expect(row.querySelector('[data-testid="vault-intake-kind"]')?.textContent?.trim()).toBe('Looks like: Contract');
    // Nothing read, nothing to show.
    expect(el.querySelector('button[aria-label="What was read from Sample scan"]')).toBeNull();
    expect(el.querySelector('tr[aria-label="Sample scan"] [data-testid="vault-intake-kind"]')).toBeNull();

    const toggle = el.querySelector('button[aria-label="What was read from Sample contract"]') as HTMLButtonElement;
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    toggle.click();
    fixture.detectChanges();

    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    const panel = el.querySelector('section[aria-label="What was read from Sample contract"]') as HTMLElement;
    expect([...panel.querySelectorAll('[data-testid="vault-read-label"]')].map((e) => e.textContent?.trim())).toEqual(['Client', 'Amount', 'Ends']);
    expect([...panel.querySelectorAll('[data-testid="vault-read-value"]')].map((e) => e.textContent?.trim())).toEqual([
      'Sample Client',
      '$2,500.00',
      'Dec 31, 2027',
    ]);
    expect(panel.querySelector('[data-testid="vault-read-deadline"]')?.textContent).toContain('Contract ends: Sample contract');
    expect(panel.textContent).toContain('90% sure');
    // Long numbers are masked before they are stored (#49): the panel says so.
    expect(panel.querySelector('[data-testid="vault-read-masked"]')?.textContent?.trim()).toBe(INTAKE_MASKED_NOTE);
    // Confirming happens in the review queue (#50).
    expect(panel.querySelector('[data-testid="vault-read-review"]')?.getAttribute('href')).toBe('/review');

    toggle.click();
    fixture.detectChanges();
    expect(el.querySelector('section[aria-label="What was read from Sample contract"]')).toBeNull();
    fixture.destroy();
  });
});
