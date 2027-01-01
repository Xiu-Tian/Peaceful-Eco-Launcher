// PEL1 is created and decoded by the bundled bridge. Reject paste errors
// before starting a local relay process; never expand a code into JSON.
export function normalizeInvite(input) {
  const code = input.replace(/\s+/g, '');
  if (!code) return '';
  if (!/^PEL1\.[A-Za-z0-9_-]{60,406}$/.test(code)) return null;
  const payload = code.slice(5).replaceAll('-', '+').replaceAll('_', '/');
  if (payload.length % 4 === 1) return null;
  const raw = atob(payload);
  if (btoa(raw).replace(/=+$/, '') !== payload) return null;
  const bytes = Uint8Array.from(raw, c => c.charCodeAt(0));
  const view = new DataView(bytes.buffer);
  const custom = (bytes[42] >> 1) === 127;
  if (!view.getUint16(40) || custom !== (bytes.length > 45)) return null;
  // CRC-16/CCITT-FALSE covers the game port and the relay as well.
  let crc = 0xffff;
  for (const byte of bytes.subarray(0, -2)) {
    crc ^= byte << 8;
    for (let i = 0; i < 8; i++) crc = ((crc << 1) ^ (crc & 0x8000 ? 0x1021 : 0)) & 0xffff;
  }
  return crc === view.getUint16(bytes.length - 2) ? code : null;
}
