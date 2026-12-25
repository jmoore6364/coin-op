import { formatSize, MAX_RECEIPT_BYTES, precheck, receiptKind } from './receipts';

describe('receipt helpers', () => {
  it('names each allowed type and passes others through', () => {
    expect(receiptKind('image/jpeg')).toBe('JPEG photo');
    expect(receiptKind('image/heic')).toBe('HEIC photo');
    expect(receiptKind('application/pdf')).toBe('PDF');
    expect(receiptKind('text/html')).toBe('Email message');
    expect(receiptKind('text/plain')).toBe('Email text');
    expect(receiptKind('image/webp')).toBe('image/webp');
  });

  it('formats sizes', () => {
    expect(formatSize(812)).toBe('812 B');
    expect(formatSize(4300)).toBe('4.2 KB');
    expect(formatSize(3.1 * 1024 * 1024)).toBe('3.1 MB');
  });

  it('refuses empty and too big files before uploading', () => {
    expect(precheck({ size: 0 })).toBe('That file is empty.');
    expect(precheck({ size: MAX_RECEIPT_BYTES + 1 })).toBe('The file is too big (15 MB at most).');
    expect(precheck({ size: MAX_RECEIPT_BYTES })).toBeNull();
    expect(precheck({ size: 1 })).toBeNull();
  });
});
