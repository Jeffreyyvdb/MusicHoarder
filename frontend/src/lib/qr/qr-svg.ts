/**
 * Minimal ISO/IEC 18004 QR Code encoder (Byte mode, Error Correction Level M, versions 1-10).
 *
 * Keeps pairing QR generation dependency-free and deterministic in both SSR and browser contexts.
 * Versions 1-10 at EC level M encode up to 213 UTF-8 bytes, comfortably covering
 * `musichoarder://pair?url=<origin>&token=<43-char-token>` payloads.
 */

interface VersionSpec {
  version: number;
  size: number;
  dataCodewords: number;
  ecPerBlock: number;
  group1Blocks: number;
  group1Data: number;
  group2Blocks: number;
  group2Data: number;
  alignment: number[];
}

// ISO/IEC 18004 Table 9 (EC Level M) for versions 1 through 10.
const VERSIONS_M: VersionSpec[] = [
  {
    version: 1,
    size: 21,
    dataCodewords: 16,
    ecPerBlock: 10,
    group1Blocks: 1,
    group1Data: 16,
    group2Blocks: 0,
    group2Data: 0,
    alignment: []
  },
  {
    version: 2,
    size: 25,
    dataCodewords: 28,
    ecPerBlock: 16,
    group1Blocks: 1,
    group1Data: 28,
    group2Blocks: 0,
    group2Data: 0,
    alignment: [6, 18]
  },
  {
    version: 3,
    size: 29,
    dataCodewords: 44,
    ecPerBlock: 26,
    group1Blocks: 1,
    group1Data: 44,
    group2Blocks: 0,
    group2Data: 0,
    alignment: [6, 22]
  },
  {
    version: 4,
    size: 33,
    dataCodewords: 64,
    ecPerBlock: 18,
    group1Blocks: 2,
    group1Data: 32,
    group2Blocks: 0,
    group2Data: 0,
    alignment: [6, 26]
  },
  {
    version: 5,
    size: 37,
    dataCodewords: 86,
    ecPerBlock: 24,
    group1Blocks: 2,
    group1Data: 43,
    group2Blocks: 0,
    group2Data: 0,
    alignment: [6, 30]
  },
  {
    version: 6,
    size: 41,
    dataCodewords: 108,
    ecPerBlock: 16,
    group1Blocks: 4,
    group1Data: 27,
    group2Blocks: 0,
    group2Data: 0,
    alignment: [6, 34]
  },
  {
    version: 7,
    size: 45,
    dataCodewords: 124,
    ecPerBlock: 18,
    group1Blocks: 4,
    group1Data: 31,
    group2Blocks: 0,
    group2Data: 0,
    alignment: [6, 22, 38]
  },
  {
    version: 8,
    size: 49,
    dataCodewords: 154,
    ecPerBlock: 22,
    group1Blocks: 2,
    group1Data: 38,
    group2Blocks: 2,
    group2Data: 39,
    alignment: [6, 24, 42]
  },
  {
    version: 9,
    size: 53,
    dataCodewords: 182,
    ecPerBlock: 22,
    group1Blocks: 3,
    group1Data: 36,
    group2Blocks: 2,
    group2Data: 37,
    alignment: [6, 26, 46]
  },
  {
    version: 10,
    size: 57,
    dataCodewords: 216,
    ecPerBlock: 26,
    group1Blocks: 4,
    group1Data: 43,
    group2Blocks: 1,
    group2Data: 44,
    alignment: [6, 28, 50]
  }
];

// Version information bitstrings for versions 7..10 (18 bits, Golay(18,6)).
const VERSION_INFO: Record<number, number> = {
  7: 0x07c94,
  8: 0x085bc,
  9: 0x09a99,
  10: 0x0a4d3
};

// GF(256) with primitive polynomial 0x11d (x^8 + x^4 + x^3 + x^2 + 1).
const GF_EXP = new Uint8Array(512);
const GF_LOG = new Uint8Array(256);
{
  let val = 1;
  for (let i = 0; i < 255; i += 1) {
    GF_EXP[i] = val;
    GF_LOG[val] = i;
    val <<= 1;
    if (val & 0x100) val ^= 0x11d;
  }
  for (let i = 255; i < 512; i += 1) {
    GF_EXP[i] = GF_EXP[i - 255];
  }
}

function gfMul(a: number, b: number): number {
  if (a === 0 || b === 0) return 0;
  return GF_EXP[GF_LOG[a] + GF_LOG[b]];
}

function reedSolomonGenerator(degree: number): Uint8Array {
  let poly = new Uint8Array([1]);
  for (let i = 0; i < degree; i += 1) {
    const next = new Uint8Array(poly.length + 1);
    const factor = GF_EXP[i];
    for (let j = 0; j < poly.length; j += 1) {
      next[j] ^= poly[j];
      next[j + 1] ^= gfMul(poly[j], factor);
    }
    poly = next;
  }
  return poly;
}

function reedSolomonRemainder(data: Uint8Array, ecLen: number): Uint8Array {
  const gen = reedSolomonGenerator(ecLen);
  const rem = new Uint8Array(ecLen);
  for (const byte of data) {
    const factor = byte ^ rem[0];
    rem.copyWithin(0, 1);
    rem[ecLen - 1] = 0;
    if (factor !== 0) {
      for (let j = 0; j < ecLen; j += 1) {
        rem[j] ^= gfMul(gen[j + 1], factor);
      }
    }
  }
  return rem;
}

function selectVersion(byteLength: number): VersionSpec {
  for (const spec of VERSIONS_M) {
    const countBits = spec.version <= 9 ? 8 : 16;
    const overheadBytes = Math.ceil((4 + countBits) / 8);
    if (byteLength + overheadBytes <= spec.dataCodewords) {
      return spec;
    }
  }
  throw new Error('QR payload exceeds supported version 10 capacity');
}

function encodeDataCodewords(bytes: Uint8Array, spec: VersionSpec): Uint8Array {
  const bits: number[] = [];
  const pushBits = (value: number, width: number) => {
    for (let i = width - 1; i >= 0; i -= 1) {
      bits.push((value >>> i) & 1);
    }
  };

  // Byte mode indicator (0100) + character count
  pushBits(0b0100, 4);
  pushBits(bytes.length, spec.version <= 9 ? 8 : 16);
  for (const b of bytes) {
    pushBits(b, 8);
  }

  const maxBits = spec.dataCodewords * 8;
  const terminator = Math.min(4, maxBits - bits.length);
  pushBits(0, terminator);
  while (bits.length % 8 !== 0) {
    bits.push(0);
  }

  const out = new Uint8Array(spec.dataCodewords);
  const byteCount = bits.length / 8;
  for (let i = 0; i < byteCount; i += 1) {
    let val = 0;
    for (let j = 0; j < 8; j += 1) {
      val = (val << 1) | bits[i * 8 + j];
    }
    out[i] = val;
  }

  const padBytes = [0xec, 0x11];
  for (let i = byteCount; i < spec.dataCodewords; i += 1) {
    out[i] = padBytes[(i - byteCount) % 2];
  }
  return out;
}

function interleaveBlocks(data: Uint8Array, spec: VersionSpec): Uint8Array {
  const dataBlocks: Uint8Array[] = [];
  const ecBlocks: Uint8Array[] = [];
  let offset = 0;

  for (let i = 0; i < spec.group1Blocks; i += 1) {
    const block = data.slice(offset, offset + spec.group1Data);
    offset += spec.group1Data;
    dataBlocks.push(block);
    ecBlocks.push(reedSolomonRemainder(block, spec.ecPerBlock));
  }
  for (let i = 0; i < spec.group2Blocks; i += 1) {
    const block = data.slice(offset, offset + spec.group2Data);
    offset += spec.group2Data;
    dataBlocks.push(block);
    ecBlocks.push(reedSolomonRemainder(block, spec.ecPerBlock));
  }

  const totalLen = spec.dataCodewords + (spec.group1Blocks + spec.group2Blocks) * spec.ecPerBlock;
  const result = new Uint8Array(totalLen);
  let pos = 0;

  const maxDataLen = Math.max(spec.group1Data, spec.group2Data);
  for (let i = 0; i < maxDataLen; i += 1) {
    for (const block of dataBlocks) {
      if (i < block.length) {
        result[pos] = block[i];
        pos += 1;
      }
    }
  }
  for (let i = 0; i < spec.ecPerBlock; i += 1) {
    for (const block of ecBlocks) {
      result[pos] = block[i];
      pos += 1;
    }
  }
  return result;
}

function placeFinder(
  modules: boolean[][],
  isFunction: boolean[][],
  row: number,
  col: number
): void {
  const size = modules.length;
  for (let dy = -1; dy <= 7; dy += 1) {
    for (let dx = -1; dx <= 7; dx += 1) {
      const r = row + dy;
      const c = col + dx;
      if (r < 0 || r >= size || c < 0 || c >= size) continue;
      const inSquare = dy >= 0 && dy <= 6 && dx >= 0 && dx <= 6;
      const dark =
        inSquare &&
        (dy === 0 ||
          dy === 6 ||
          dx === 0 ||
          dx === 6 ||
          (dy >= 2 && dy <= 4 && dx >= 2 && dx <= 4));
      modules[r][c] = dark;
      isFunction[r][c] = true;
    }
  }
}

function placeAlignment(
  modules: boolean[][],
  isFunction: boolean[][],
  centerRow: number,
  centerCol: number
): void {
  for (let dy = -2; dy <= 2; dy += 1) {
    for (let dx = -2; dx <= 2; dx += 1) {
      const dist = Math.max(Math.abs(dy), Math.abs(dx));
      modules[centerRow + dy][centerCol + dx] = dist !== 1;
      isFunction[centerRow + dy][centerCol + dx] = true;
    }
  }
}

function formatBits(mask: number): number {
  // EC level M = 00
  const data = (0b00 << 3) | mask;
  let rem = data << 10;
  for (let i = 14; i >= 10; i -= 1) {
    if ((rem >>> i) & 1) rem ^= 0x537 << (i - 10);
  }
  return ((data << 10) | rem) ^ 0x5412;
}

function applyFormatBits(modules: boolean[][], isFunction: boolean[][], mask: number): void {
  const size = modules.length;
  const bits = formatBits(mask);

  for (let i = 0; i <= 5; i += 1) {
    modules[8][i] = ((bits >>> (14 - i)) & 1) === 1;
    isFunction[8][i] = true;
  }
  modules[8][7] = ((bits >>> 8) & 1) === 1;
  isFunction[8][7] = true;
  modules[8][8] = ((bits >>> 7) & 1) === 1;
  isFunction[8][8] = true;
  modules[7][8] = ((bits >>> 6) & 1) === 1;
  isFunction[7][8] = true;
  for (let i = 9; i < 15; i += 1) {
    modules[14 - i][8] = ((bits >>> (14 - i)) & 1) === 1;
    isFunction[14 - i][8] = true;
  }

  for (let i = 0; i < 8; i += 1) {
    modules[size - 1 - i][8] = ((bits >>> (14 - i)) & 1) === 1;
    isFunction[size - 1 - i][8] = true;
  }
  for (let i = 7; i < 15; i += 1) {
    modules[8][size - 15 + i] = ((bits >>> (14 - i)) & 1) === 1;
    isFunction[8][size - 15 + i] = true;
  }
  modules[size - 8][8] = true;
  isFunction[size - 8][8] = true;
}

function applyVersionBits(modules: boolean[][], isFunction: boolean[][], version: number): void {
  const bits = VERSION_INFO[version];
  if (bits === undefined) return;
  const size = modules.length;
  for (let i = 0; i < 18; i += 1) {
    const bit = ((bits >>> i) & 1) === 1;
    const row = Math.floor(i / 3);
    const col = size - 11 + (i % 3);
    modules[row][col] = bit;
    isFunction[row][col] = true;
    modules[col][row] = bit;
    isFunction[col][row] = true;
  }
}

function maskCondition(mask: number, row: number, col: number): boolean {
  switch (mask) {
    case 0:
      return (row + col) % 2 === 0;
    case 1:
      return row % 2 === 0;
    case 2:
      return col % 3 === 0;
    case 3:
      return (row + col) % 3 === 0;
    case 4:
      return (Math.floor(row / 2) + Math.floor(col / 3)) % 2 === 0;
    case 5:
      return ((row * col) % 2) + ((row * col) % 3) === 0;
    case 6:
      return (((row * col) % 2) + ((row * col) % 3)) % 2 === 0;
    default:
      return (((row + col) % 2) + ((row * col) % 3)) % 2 === 0;
  }
}

function penaltyScore(modules: boolean[][]): number {
  const size = modules.length;
  let score = 0;

  // Adjacent modules in row/column
  for (let r = 0; r < size; r += 1) {
    let runRow = 1;
    let runCol = 1;
    for (let c = 1; c < size; c += 1) {
      if (modules[r][c] === modules[r][c - 1]) {
        runRow += 1;
      } else {
        if (runRow >= 5) score += 3 + (runRow - 5);
        runRow = 1;
      }
      if (modules[c][r] === modules[c - 1][r]) {
        runCol += 1;
      } else {
        if (runCol >= 5) score += 3 + (runCol - 5);
        runCol = 1;
      }
    }
    if (runRow >= 5) score += 3 + (runRow - 5);
    if (runCol >= 5) score += 3 + (runCol - 5);
  }

  // 2x2 blocks
  for (let r = 0; r < size - 1; r += 1) {
    for (let c = 0; c < size - 1; c += 1) {
      const color = modules[r][c];
      if (
        modules[r][c + 1] === color &&
        modules[r + 1][c] === color &&
        modules[r + 1][c + 1] === color
      ) {
        score += 3;
      }
    }
  }

  // Dark ratio
  let dark = 0;
  for (let r = 0; r < size; r += 1) {
    for (let c = 0; c < size; c += 1) {
      if (modules[r][c]) dark += 1;
    }
  }
  const ratio = (dark * 100) / (size * size);
  score += Math.floor(Math.abs(ratio - 50) / 5) * 10;

  return score;
}

/** Generates a boolean QR matrix (true = dark module) for the given UTF-8 text. */
export function generateQrMatrix(text: string): boolean[][] {
  const bytes = new TextEncoder().encode(text);
  const spec = selectVersion(bytes.length);
  const data = encodeDataCodewords(bytes, spec);
  const codewords = interleaveBlocks(data, spec);
  const size = spec.size;

  const baseModules: boolean[][] = Array.from({ length: size }, () =>
    Array.from({ length: size }, () => false)
  );
  const isFunction: boolean[][] = Array.from({ length: size }, () =>
    Array.from({ length: size }, () => false)
  );

  // Finder patterns
  placeFinder(baseModules, isFunction, 0, 0);
  placeFinder(baseModules, isFunction, 0, size - 7);
  placeFinder(baseModules, isFunction, size - 7, 0);

  // Timing patterns
  for (let i = 8; i < size - 8; i += 1) {
    const dark = i % 2 === 0;
    baseModules[6][i] = dark;
    isFunction[6][i] = true;
    baseModules[i][6] = dark;
    isFunction[i][6] = true;
  }

  // Alignment patterns
  const centers = spec.alignment;
  const last = centers.length - 1;
  for (const [i, r] of centers.entries()) {
    for (const [j, c] of centers.entries()) {
      // Only the three corners are taken by finders. The marks on the timing lines are drawn.
      if ((i === 0 && (j === 0 || j === last)) || (i === last && j === 0)) continue;
      placeAlignment(baseModules, isFunction, r, c);
    }
  }

  // Reserve format & version information areas
  applyFormatBits(baseModules, isFunction, 0);
  applyVersionBits(baseModules, isFunction, spec.version);

  // Place data bits in upward/downward zigzag
  let bitIndex = 0;
  const totalBits = codewords.length * 8;
  for (let right = size - 1; right >= 1; right -= 2) {
    if (right === 6) right = 5;
    const upward = ((right + 1) & 2) === 0;
    for (let vert = 0; vert < size; vert += 1) {
      const row = upward ? size - 1 - vert : vert;
      for (let j = 0; j < 2; j += 1) {
        const col = right - j;
        if (isFunction[row][col]) continue;
        let dark = false;
        if (bitIndex < totalBits) {
          const cw = codewords[bitIndex >>> 3];
          dark = ((cw >>> (7 - (bitIndex & 7))) & 1) === 1;
          bitIndex += 1;
        }
        baseModules[row][col] = dark;
      }
    }
  }

  // Evaluate all 8 masks and select the lowest penalty
  let bestMask = 0;
  let bestScore = Number.POSITIVE_INFINITY;
  let bestMatrix = baseModules;

  for (let mask = 0; mask < 8; mask += 1) {
    const candidate = baseModules.map((row, r) =>
      row.map((val, c) => (isFunction[r][c] ? val : val !== maskCondition(mask, r, c)))
    );
    applyFormatBits(candidate, isFunction, mask);
    const score = penaltyScore(candidate);
    if (score < bestScore) {
      bestScore = score;
      bestMask = mask;
      bestMatrix = candidate;
    }
  }

  applyFormatBits(bestMatrix, isFunction, bestMask);
  return bestMatrix;
}

/** Renders a crisp SVG path string + viewBox dimensions for a QR matrix with a 4-module quiet zone. */
export function buildQrSvgData(
  text: string,
  quietZone = 4
): { viewBox: string; path: string; size: number } {
  const matrix = generateQrMatrix(text);
  const dim = matrix.length;
  const total = dim + quietZone * 2;
  const commands: string[] = [];

  for (let r = 0; r < dim; r += 1) {
    for (let c = 0; c < dim; c += 1) {
      if (matrix[r][c]) {
        commands.push(`M${c + quietZone} ${r + quietZone}h1v1h-1z`);
      }
    }
  }

  return {
    viewBox: `0 0 ${total} ${total}`,
    path: commands.join(''),
    size: total
  };
}
