/** Vendor packets (#28): helpers for the packet templates on the Inventory page. The API checks everything again. */

/** Same limits as the API. */
export const MAX_PACKET_NAME = 120;
export const MAX_PACKET_RECIPIENT = 120;
export const MAX_PACKET_DOCUMENTS = 25;

/** Why the template cannot be saved, or null when it can. */
export function precheckPacket(name: string, recipient: string, documentIds: readonly string[]): string | null {
  if (!name.trim()) return 'Give the packet a name.';
  if (name.trim().length > MAX_PACKET_NAME) return `Keep the name to ${MAX_PACKET_NAME} characters.`;
  if (recipient.trim().length > MAX_PACKET_RECIPIENT) return `Keep the recipient to ${MAX_PACKET_RECIPIENT} characters.`;
  if (documentIds.length === 0) return 'Choose at least one document.';
  if (documentIds.length > MAX_PACKET_DOCUMENTS) return `A packet holds at most ${MAX_PACKET_DOCUMENTS} documents.`;
  return null;
}

/** The list with the item at <index> moved one place earlier (-1) or later (+1); unchanged at either end. */
export function moveItem<T>(list: readonly T[], index: number, by: -1 | 1): T[] {
  const to = index + by;
  if (index < 0 || index >= list.length || to < 0 || to >= list.length) return [...list];
  const next = [...list];
  [next[index], next[to]] = [next[to], next[index]];
  return next;
}

/** A listed document's title, or a plain note when it is no longer in the list (deleted). */
export function listedTitle(id: string, titles: ReadonlyMap<string, string>): string {
  return titles.get(id) ?? 'A deleted document (left out)';
}

/** Saves a file the page has fetched (the packet's ZIP) under the given name, as a download in this tab. */
export function saveFile(file: Blob, name: string): void {
  const url = URL.createObjectURL(file);
  const a = document.createElement('a');
  a.href = url;
  a.download = name;
  a.rel = 'noopener';
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}
