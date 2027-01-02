import { HttpHeaders } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { Api } from '../../api/api';
import { checkVaultPacket } from '../../api/fn/documents/check-vault-packet';
import { createVaultPacket } from '../../api/fn/documents/create-vault-packet';
import { createVaultPacketLink } from '../../api/fn/documents/create-vault-packet-link';
import { deleteVaultPacket } from '../../api/fn/documents/delete-vault-packet';
import { downloadVaultPacket } from '../../api/fn/documents/download-vault-packet';
import { listVaultPacketLinks } from '../../api/fn/documents/list-vault-packet-links';
import { listVaultPackets } from '../../api/fn/documents/list-vault-packets';
import { revokeVaultPacketLink } from '../../api/fn/documents/revoke-vault-packet-link';
import { updateVaultPacket } from '../../api/fn/documents/update-vault-packet';
import { VaultDocumentResponse } from '../../api/models/vault-document-response';
import { VaultPacketCheckResponse } from '../../api/models/vault-packet-check-response';
import { VaultPacketResponse } from '../../api/models/vault-packet-response';
import { deferred, Deferred, FakeApi, settle } from '../../testing/fake-api';
import { listedTitle, moveItem, precheckPacket } from './packets';
import { PacketsPanel } from './packets.panel';

describe('packet helpers (#28)', () => {
  it('asks for a name and one to 25 documents', () => {
    expect(precheckPacket('Sample Client vendor packet', '', ['a'])).toBeNull();
    expect(precheckPacket('  ', '', ['a'])).toBe('Give the packet a name.');
    expect(precheckPacket('x'.repeat(121), '', ['a'])).toBe('Keep the name to 120 characters.');
    expect(precheckPacket('Sample', 'y'.repeat(121), ['a'])).toBe('Keep the recipient to 120 characters.');
    expect(precheckPacket('Sample', '', [])).toBe('Choose at least one document.');
    expect(precheckPacket('Sample', '', Array.from({ length: 26 }, (_, i) => `d${i}`))).toBe('A packet holds at most 25 documents.');
  });

  it('moves an item one place and leaves the ends alone', () => {
    expect(moveItem(['a', 'b', 'c'], 2, -1)).toEqual(['a', 'c', 'b']);
    expect(moveItem(['a', 'b', 'c'], 0, 1)).toEqual(['b', 'a', 'c']);
    expect(moveItem(['a', 'b', 'c'], 0, -1)).toEqual(['a', 'b', 'c']);
    expect(moveItem(['a', 'b', 'c'], 2, 1)).toEqual(['a', 'b', 'c']);
  });

  it('names a document no longer listed', () => {
    const titles = new Map([['a', 'Sample W-9']]);
    expect(listedTitle('a', titles)).toBe('Sample W-9');
    expect(listedTitle('gone', titles)).toBe('A deleted document (left out)');
  });
});

function doc(id: string, title: string, type: VaultDocumentResponse['type'] = 'W9'): VaultDocumentResponse {
  return {
    id,
    entityId: 'b',
    type,
    title,
    expiresOn: null,
    createdAt: '2026-12-20T10:00:00Z',
    version: 1,
    fileName: `${title}.pdf`,
    contentType: 'application/pdf',
    length: 1200,
    versionUploadedAt: '2026-12-20T10:00:00Z',
    fileUrl: `/api/documents/vault/${id}/file?entityId=b`,
    versions: [],
    powerUpPosition: null,
    expiry: 'None',
    daysToExpiry: null,
    isIdDocument: type === 'Passport' || type === 'DriversLicense' || type === 'StateId' || type === 'GovernmentId',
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

function packet(id: string, name: string, documentIds: string[], entityId = 'b'): VaultPacketResponse {
  return { id, entityId, name, recipientLabel: 'Sample Client', documentIds, createdAt: '2026-12-20T10:00:00Z', updatedAt: '2026-12-20T10:00:00Z' };
}

function check(id: string, warnings: string[] = [], included = 2): VaultPacketCheckResponse {
  return { packetId: id, items: [], warnings, included, zipName: 'Sample.zip' };
}

describe('PacketsPanel', () => {
  let api: FakeApi;
  let lists: Map<string, Deferred<VaultPacketResponse[]>[]>;
  let downloads: { name: string; size: number }[];
  let zips: { id: string; entityId: string }[];

  beforeEach(async () => {
    localStorage.clear();
    lists = new Map();
    downloads = [];
    zips = [];
    api = new FakeApi().on(downloadVaultPacket, (p) => {
      zips.push(p);
      return {
        body: new Blob(['PK zip bytes']),
        headers: new HttpHeaders({ 'Content-Disposition': "attachment; filename=Sample.zip; filename*=UTF-8''Sample%20packet.zip" }),
      };
    }).on(listVaultPackets, (p) => {
      const d = deferred<VaultPacketResponse[]>();
      lists.set(p.entityId, [...(lists.get(p.entityId) ?? []), d]);
      return d.promise;
    });
    await TestBed.configureTestingModule({ imports: [PacketsPanel], providers: [{ provide: Api, useValue: api }] }).compileComponents();
  });

  async function render(entityId = 'b', documents = [doc('d1', 'Sample W-9'), doc('d2', 'Sample COI'), doc('d3', 'Sample formation')]) {
    const fixture = TestBed.createComponent(PacketsPanel);
    fixture.componentInstance.saveZip = (file, name) => downloads.push({ name, size: file.size });
    fixture.componentRef.setInput('entityId', entityId);
    fixture.componentRef.setInput('documents', documents);
    fixture.detectChanges();
    await settle();
    return fixture;
  }

  async function answer(fixture: { detectChanges(): void }, entity: string, list: VaultPacketResponse[]) {
    lists.get(entity)!.at(-1)!.resolve(list);
    await settle();
    fixture.detectChanges();
  }

  const el = (fixture: { nativeElement: unknown }) => fixture.nativeElement as HTMLElement;
  const names = (root: HTMLElement) => Array.from(root.querySelectorAll('[data-testid="packet-name"]')).map((n) => n.textContent?.trim());
  const button = (root: HTMLElement, label: string) => root.querySelector(`button[aria-label="${label}"]`) as HTMLButtonElement;
  const byText = (root: HTMLElement, text: string) =>
    Array.from(root.querySelectorAll('button')).find((b) => b.textContent?.trim() === text) as HTMLButtonElement;

  it('lists the player packets with their documents and keeps the newest player when an older answer comes late', async () => {
    const fixture = await render();
    const root = el(fixture);
    expect(root.querySelector('section')!.getAttribute('aria-busy')).toBe('true');

    fixture.componentRef.setInput('entityId', 'p');
    fixture.detectChanges();
    await settle();
    await answer(fixture, 'p', [packet('k2', 'Sample personal packet', [], 'p')]);
    lists.get('b')![0].resolve([packet('k1', 'Sample business packet', ['d1'])]);
    await settle();
    fixture.detectChanges();

    expect(names(root)).toEqual(['Sample personal packet']);
    expect(root.querySelector('section')!.getAttribute('aria-busy')).toBe('false');
  });

  it('shows each listed document by title, and a deleted one as left out', async () => {
    const fixture = await render();
    await answer(fixture, 'b', [packet('k1', 'Sample Client vendor packet', ['d2', 'gone', 'd1'])]);
    const items = Array.from(el(fixture).querySelectorAll('[data-testid="packet-document"]')).map((n) => n.textContent?.trim());
    expect(items).toEqual(['1. Sample COI', '2. A deleted document (left out)', '3. Sample W-9']);
    expect(el(fixture).querySelector('[data-testid="packet-recipient"]')?.textContent?.trim()).toBe('for Sample Client');
  });

  it('saves a new packet with its documents in the chosen order', async () => {
    const saves: any[] = [];
    api.on(createVaultPacket, (p) => {
      saves.push(p);
      return packet('k9', p.body.name, p.body.documentIds);
    });
    const fixture = await render();
    await answer(fixture, 'b', []);
    const root = el(fixture);

    byText(root, 'New packet').click();
    fixture.detectChanges();
    byText(root, 'SAVE PACKET').click();
    await settle();
    fixture.detectChanges();
    expect(root.querySelector('[role="alert"]')?.textContent?.trim()).toBe('Give the packet a name.');

    const name = root.querySelector('input[formcontrolname="name"]') as HTMLInputElement;
    name.value = 'Sample Client vendor packet';
    name.dispatchEvent(new Event('input'));
    const add = root.querySelector('select[aria-label="Add a document to the packet"]') as HTMLSelectElement;
    for (const id of ['d1', 'd3']) {
      add.value = id;
      add.dispatchEvent(new Event('change'));
      fixture.detectChanges();
    }
    button(root, 'Move Sample formation up').click();
    fixture.detectChanges();
    expect(Array.from(root.querySelectorAll('[data-testid="packet-chosen-title"]')).map((n) => n.textContent?.trim())).toEqual([
      'Sample formation',
      'Sample W-9',
    ]);

    byText(root, 'SAVE PACKET').click();
    await settle();
    fixture.detectChanges();
    expect(saves).toEqual([{ entityId: 'b', body: { name: 'Sample Client vendor packet', recipientLabel: null, documentIds: ['d3', 'd1'] } }]);
    expect(names(root)).toEqual(['Sample Client vendor packet']);
    expect(root.querySelector('form')).toBeNull();
  });

  it('never offers an ID document for a packet (#30)', async () => {
    const fixture = await render('b', [doc('d1', 'Sample W-9'), doc('d4', 'Passport', 'Passport'), doc('d5', "Driver's license", 'DriversLicense')]);
    await answer(fixture, 'b', []);
    const root = el(fixture);

    byText(root, 'New packet').click();
    fixture.detectChanges();
    const add = root.querySelector('select[aria-label="Add a document to the packet"]') as HTMLSelectElement;
    const offered = Array.from(add.querySelectorAll('option')).map((o) => o.value).filter((v) => v);
    expect(offered).toEqual(['d1']);
    expect(root.querySelector('[data-testid="packet-id-note"]')?.textContent).toContain('ID documents');
  });

  it('edits a packet: the form starts from it and the change is sent', async () => {
    const updates: any[] = [];
    api.on(updateVaultPacket, (p) => {
      updates.push(p);
      return { ...packet('k1', p.body.name, p.body.documentIds), recipientLabel: p.body.recipientLabel };
    });
    const fixture = await render();
    await answer(fixture, 'b', [packet('k1', 'Sample packet', ['d1', 'd2'])]);
    const root = el(fixture);

    button(root, 'Edit packet Sample packet').click();
    fixture.detectChanges();
    expect((root.querySelector('input[formcontrolname="name"]') as HTMLInputElement).value).toBe('Sample packet');
    button(root, 'Take Sample W-9 out').click();
    fixture.detectChanges();
    byText(root, 'SAVE PACKET').click();
    await settle();
    fixture.detectChanges();

    expect(updates).toEqual([{ id: 'k1', entityId: 'b', body: { name: 'Sample packet', recipientLabel: 'Sample Client', documentIds: ['d2'] } }]);
    expect(root.querySelector('[data-testid="packet-count"]')?.textContent?.trim()).toBe('1 document');
  });

  it('downloads in one click when nothing needs a warning', async () => {
    api.on(checkVaultPacket, (p) => check(p.id));
    const fixture = await render();
    await answer(fixture, 'b', [packet('k1', 'Sample packet', ['d1', 'd2'])]);
    const root = el(fixture);

    button(root, 'Get packet Sample packet').click();
    await settle();
    fixture.detectChanges();

    // The ZIP is asked for with the API's POST (getting it records the send), then saved under the server's name.
    expect(zips).toEqual([{ id: 'k1', entityId: 'b' }]);
    expect(downloads).toEqual([{ name: 'Sample packet.zip', size: 12 }]);
    expect(root.querySelector('[data-testid="packet-status"]')?.textContent?.trim()).toBe('Packet downloaded: Sample packet.zip.');
    expect(root.querySelector('[data-testid="packet-warnings"]')).toBeNull();
  });

  it('says so when the ZIP could not be got, and saves nothing', async () => {
    api.on(checkVaultPacket, (p) => check(p.id)).on(downloadVaultPacket, () => Promise.reject({ status: 500, error: new Blob([]) }));
    const fixture = await render();
    await answer(fixture, 'b', [packet('k1', 'Sample packet', ['d1', 'd2'])]);
    const root = el(fixture);

    button(root, 'Get packet Sample packet').click();
    await settle();
    fixture.detectChanges();

    expect(downloads).toEqual([]);
    expect(root.querySelector('[role="alert"]')?.textContent?.trim()).toBe('Could not get the packet. Try again.');
    expect(button(root, 'Get packet Sample packet').disabled).toBe(false);
  });

  it('shows the warnings first and downloads only after "Yes"', async () => {
    api.on(checkVaultPacket, (p) => check(p.id, ['Sample COI (document 2) was deleted. It is left out.'], 1));
    const fixture = await render();
    await answer(fixture, 'b', [packet('k1', 'Sample packet', ['d1', 'd2'])]);
    const root = el(fixture);

    button(root, 'Get packet Sample packet').click();
    await settle();
    fixture.detectChanges();
    expect(zips).toEqual([]);
    expect(downloads).toEqual([]);
    expect(Array.from(root.querySelectorAll('[data-testid="packet-warning"]')).map((n) => n.textContent?.trim())).toEqual([
      'Sample COI (document 2) was deleted. It is left out.',
    ]);

    byText(root, 'Cancel').click();
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="packet-warnings"]')).toBeNull();

    button(root, 'Get packet Sample packet').click();
    await settle();
    fixture.detectChanges();
    byText(root, 'Yes, download it').click();
    await settle();
    fixture.detectChanges();
    expect(zips).toEqual([{ id: 'k1', entityId: 'b' }]);
    expect(downloads).toEqual([{ name: 'Sample packet.zip', size: 12 }]);
  });

  it('says so when every document was deleted', async () => {
    api.on(checkVaultPacket, (p) => check(p.id, ['Document 1 is no longer in Inventory. It is left out.'], 0));
    const fixture = await render();
    await answer(fixture, 'b', [packet('k1', 'Sample packet', ['gone'])]);
    const root = el(fixture);

    button(root, 'Get packet Sample packet').click();
    await settle();
    fixture.detectChanges();
    expect(downloads).toEqual([]);
    expect(root.querySelector('[role="alert"]')?.textContent?.trim()).toBe(
      'None of its documents can go out: they were all deleted. Edit the packet first.',
    );
  });

  it('makes a 7-day packet link, copies it and lists it for revoking', async () => {
    const written: string[] = [];
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText: (t: string) => (written.push(t), Promise.resolve()) } });
    const made: any[] = [];
    api.on(checkVaultPacket, (p) => check(p.id));
    api.on(createVaultPacketLink, (p) => {
      made.push(p);
      return { url: '/api/documents/shared/packets/tok', warnings: [], link: {} };
    });
    const link = { id: 'l1', documents: 2, createdAt: '2026-12-20T10:00:00Z', createdBy: 'owner', expiresAt: '2026-12-27T10:00:00Z', revokedAt: null, state: 'Active', opens: 0, lastOpenedAt: null };
    api.on(listVaultPacketLinks, () => [link]);
    const revokes: any[] = [];
    api.on(revokeVaultPacketLink, (p) => revokes.push(p));
    const fixture = await render();
    await answer(fixture, 'b', [packet('k1', 'Sample packet', ['d1', 'd2'])]);
    const root = el(fixture);

    button(root, 'Share link of packet Sample packet').click();
    await settle();
    await settle();
    fixture.detectChanges();
    expect(made).toEqual([{ id: 'k1', entityId: 'b', body: { days: 7 } }]);
    const url = (root.querySelector('[data-testid="packet-link-url"]') as HTMLInputElement).value;
    expect(url).toBe(`${window.location.origin}/api/documents/shared/packets/tok`);
    expect(written).toEqual([url]);
    expect(root.querySelector('[data-testid="packet-status"]')?.textContent?.trim()).toBe('Link copied. It lasts 7 days.');

    button(root, 'Links of packet Sample packet').click();
    await settle();
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="packet-link-state"]')?.textContent?.trim()).toBe('active');
    button(root, 'Revoke packet link').click();
    fixture.detectChanges();
    byText(root, 'Yes, revoke').click();
    await settle();
    expect(revokes).toEqual([{ id: 'k1', linkId: 'l1', entityId: 'b' }]);
  });

  it('deletes a packet only after the inline confirm', async () => {
    const deletes: any[] = [];
    api.on(deleteVaultPacket, (p) => deletes.push(p));
    const fixture = await render();
    await answer(fixture, 'b', [packet('k1', 'Sample packet', ['d1'])]);
    const root = el(fixture);

    button(root, 'Delete packet Sample packet').click();
    fixture.detectChanges();
    expect(deletes).toEqual([]);
    byText(root, 'Yes, delete').click();
    await settle();
    fixture.detectChanges();
    expect(deletes).toEqual([{ id: 'k1', entityId: 'b' }]);
    expect(names(root)).toEqual([]);
  });
});
