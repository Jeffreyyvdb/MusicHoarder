import { describe, expect, it } from 'vitest';
import { buildQrSvgData, generateQrMatrix } from './qr-svg.ts';

describe('qr-svg', () => {
  it('encodes a pairing deep link into a valid square matrix with finder patterns', () => {
    const payload =
      'musichoarder://pair?url=https%3A%2F%2Fmusic.example.com&token=AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-abcde';
    const matrix = generateQrMatrix(payload);

    expect(matrix.length).toBeGreaterThanOrEqual(29);
    expect(matrix.every((row) => row.length === matrix.length)).toBe(true);

    // Top-left 7x7 finder border is dark
    for (let i = 0; i < 7; i += 1) {
      expect(matrix[0][i]).toBe(true);
      expect(matrix[6][i]).toBe(true);
      expect(matrix[i][0]).toBe(true);
      expect(matrix[i][6]).toBe(true);
    }
    // Center 3x3 of top-left finder is dark
    expect(matrix[3][3]).toBe(true);
    // Separator around top-left finder is light
    expect(matrix[7][0]).toBe(false);
    expect(matrix[0][7]).toBe(false);
  });

  it.each([
    [10, 1],
    [60, 4],
    [130, 8]
  ])('stores the same format bits in both places (%i bytes, version %i)', (length, version) => {
    const matrix = generateQrMatrix('a'.repeat(length));
    const size = matrix.length;
    expect(size).toBe(17 + 4 * version);

    const first = [
      ...[0, 1, 2, 3, 4, 5, 7, 8].map((column) => matrix[8][column]),
      ...[7, 5, 4, 3, 2, 1, 0].map((row) => matrix[row][8])
    ];
    const second = [
      ...Array.from({ length: 7 }, (_, i) => matrix[size - 1 - i][8]),
      ...Array.from({ length: 8 }, (_, i) => matrix[8][size - 8 + i])
    ];
    expect(second).toEqual(first);
  });

  it('draws the alignment marks that sit on the timing lines from version 7 up', () => {
    const matrix = generateQrMatrix('a'.repeat(130)); // version 8: marks at 6, 24 and 42
    for (const [row, column] of [
      [6, 24],
      [24, 6],
      [24, 24],
      [42, 42]
    ]) {
      const ring = [-2, -1, 0, 1, 2].map((d) => matrix[row - 2][column + d]);
      expect(ring).toEqual([true, true, true, true, true]);
      expect(matrix[row - 1][column]).toBe(false);
      expect(matrix[row][column]).toBe(true);
    }
  });

  it('produces deterministic SVG path data with quiet zone', () => {
    const payload = 'musichoarder://pair?url=http%3A%2F%2F192.168.1.50%3A3000&token=test-token-123';
    const first = buildQrSvgData(payload);
    const second = buildQrSvgData(payload);

    expect(first).toEqual(second);
    expect(first.viewBox).toBe(`0 0 ${first.size} ${first.size}`);
    expect(first.path.startsWith('M4 4h1v1h-1z')).toBe(true);
  });
});
