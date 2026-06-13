// H.264 helpers for the WebCodecs path: Annex-B NAL splitting, AVCC framing, and
// AVCDecoderConfigurationRecord construction from SPS/PPS.

/** Split an Annex-B byte stream into its NAL units (without start codes). */
export function parseNALUnits(data: Uint8Array): Uint8Array[] {
  const units: Uint8Array[] = [];
  let i = 0;
  while (i < data.length - 3) {
    if (data[i] === 0 && data[i + 1] === 0) {
      let scLen: number;
      if (data[i + 2] === 1) scLen = 3;
      else if (data[i + 2] === 0 && i + 3 < data.length && data[i + 3] === 1) scLen = 4;
      else { i++; continue; }
      const nalStart = i + scLen;
      let nalEnd = data.length;
      for (let j = nalStart + 1; j < data.length - 3; j++) {
        if (data[j] === 0 && data[j + 1] === 0 &&
            (data[j + 2] === 1 || (data[j + 2] === 0 && j + 3 < data.length && data[j + 3] === 1))) {
          nalEnd = j; break;
        }
      }
      units.push(data.subarray(nalStart, nalEnd));
      i = nalEnd;
    } else i++;
  }
  return units;
}

/** Concatenate NAL units in AVCC (length-prefixed) form. */
export function nalUnitsToAVCC(units: Uint8Array[]): Uint8Array {
  let totalLen = 0;
  for (const u of units) totalLen += 4 + u.length;
  const out = new Uint8Array(totalLen);
  let offset = 0;
  for (const u of units) {
    out[offset] = (u.length >> 24) & 0xff; out[offset + 1] = (u.length >> 16) & 0xff;
    out[offset + 2] = (u.length >> 8) & 0xff; out[offset + 3] = u.length & 0xff;
    out.set(u, offset + 4); offset += 4 + u.length;
  }
  return out;
}

/** Build an AVCDecoderConfigurationRecord (the WebCodecs `description`) from SPS+PPS. */
export function buildAVCConfig(sps: Uint8Array, pps: Uint8Array): Uint8Array {
  const len = 11 + sps.length + pps.length;
  const buf = new Uint8Array(len);
  buf[0] = 1; buf[1] = sps[1]; buf[2] = sps[2]; buf[3] = sps[3]; buf[4] = 0xff; buf[5] = 0xe1;
  buf[6] = (sps.length >> 8) & 0xff; buf[7] = sps.length & 0xff; buf.set(sps, 8);
  buf[8 + sps.length] = 1; buf[9 + sps.length] = (pps.length >> 8) & 0xff; buf[10 + sps.length] = pps.length & 0xff;
  buf.set(pps, 11 + sps.length);
  return buf;
}

/** NAL unit type (lower 5 bits of the header byte). 7=SPS, 8=PPS, 6=SEI, 5=IDR. */
export const nalType = (u: Uint8Array): number => u[0] & 0x1f;
