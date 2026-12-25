/** Receipts (#17): helpers for the upload page. The API checks every file by its content; these only save a wasted upload. */

/** Same limit as the API. */
export const MAX_RECEIPT_BYTES = 15 * 1024 * 1024;

/** For the file picker. Extensions too: some systems give HEIC files no type. */
export const RECEIPT_ACCEPT = 'image/jpeg,image/png,image/heic,image/heif,application/pdf,.jpg,.jpeg,.png,.heic,.heif,.pdf';

const KIND: Record<string, string> = {
  'image/jpeg': 'JPEG photo',
  'image/png': 'PNG image',
  'image/heic': 'HEIC photo',
  'image/heif': 'HEIF photo',
  'application/pdf': 'PDF',
  // Picked up from email with no attachment (#18): the message itself.
  'text/html': 'Email message',
  'text/plain': 'Email text',
};

/** What the file is, in words. */
export function receiptKind(contentType: string): string {
  return KIND[contentType] ?? contentType;
}

/** A file size the way people read it: 812 B, 4.2 KB, 3.1 MB. */
export function formatSize(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
}

/** Why a picked file cannot be sent, or null when it may be. */
export function precheck(file: { size: number }): string | null {
  if (file.size === 0) return 'That file is empty.';
  if (file.size > MAX_RECEIPT_BYTES) return 'The file is too big (15 MB at most).';
  return null;
}

/** An upload time in the viewer's own time zone, like "Dec 25, 2026, 3:04 PM". */
export function formatUploaded(at: string): string {
  return new Date(at).toLocaleString('en-US', { dateStyle: 'medium', timeStyle: 'short' });
}
