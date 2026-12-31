// PEL1 is a sharing format, not a new relay protocol. These defaults are
// part of the wire format; do not change them when the module changes.
const defaults = {
  version: 1, edition: 'java', host: '10.144.144.1', relay: 'tcp://101.251.179.30:11010'
};
const knownKeys = new Set([...Object.keys(defaults), 'room', 'secret', 'port', 'relayOnly', 'createdAt']);
const base64url = raw => btoa(raw).replaceAll('+', '-').replaceAll('/', '_').replace(/=+$/, '');
const fromBase64url = text => atob(text.replaceAll('-', '+').replaceAll('_', '/'));

// CRC-16/CCITT-FALSE detects copy errors, not authenticity.
function checksum(bytes) {
  let crc = 0xffff;
  for (const byte of bytes.subarray(0, 43)) {
    crc ^= byte << 8;
    for (let i = 0; i < 8; i++) crc = ((crc << 1) ^ (crc & 0x8000 ? 0x1021 : 0)) & 0xffff;
  }
  return crc;
}

export function compactInvite(invite) {
  if (invite.length > 8192 || !/^MCET1\.[A-Za-z0-9_-]+$/.test(invite)) return invite;
  let room;
  try {
    room = JSON.parse(fromBase64url(invite.slice(6)));
  } catch { return invite; }
  // Never silently discard custom routes or new connection options.
  if (!room || Object.keys(room).some(key => !knownKeys.has(key))
      || Object.entries(defaults).some(([key, value]) => room[key] !== value)
      || typeof room.room !== 'string' || !/^mc-[a-f0-9]{16}$/.test(room.room)
      || typeof room.secret !== 'string' || !/^[a-f0-9]{64}$/.test(room.secret)
      || typeof room.relayOnly !== 'boolean' || !Number.isInteger(room.port)
      || room.port < 1 || room.port > 65535) return invite;

  // 8-byte room ID | full 32-byte secret | port (BE) | relay flag | CRC (BE).
  // createdAt is informational and is not used by Read-InviteCode or join.
  const bytes = new Uint8Array(45);
  const view = new DataView(bytes.buffer);
  const hex = room.room.slice(3) + room.secret;
  for (let i = 0; i < 40; i++) bytes[i] = parseInt(hex.slice(2 * i, 2 * i + 2), 16);
  view.setUint16(40, room.port);
  bytes[42] = Number(room.relayOnly);
  view.setUint16(43, checksum(bytes));
  return 'PEL1.' + base64url(String.fromCharCode(...bytes));
}

export function expandInvite(input) {
  const code = input.replace(/\s+/g, '');
  if (!code.startsWith('PEL1.')) return code; // Original codes go through module validation.
  if (!/^PEL1\.[A-Za-z0-9_-]{60}$/.test(code)) return null;
  const bytes = Uint8Array.from(fromBase64url(code.slice(5)), c => c.charCodeAt(0));
  const view = new DataView(bytes.buffer);
  const port = view.getUint16(40);
  if (!port || bytes[42] > 1 || view.getUint16(43) !== checksum(bytes)) return null;
  const hex = Array.from(bytes.subarray(0, 40), b => b.toString(16).padStart(2, '0')).join('');
  return 'MCET1.' + base64url(JSON.stringify({
    ...defaults, room: 'mc-' + hex.slice(0, 16), secret: hex.slice(16), port, relayOnly: !!bytes[42]
  }));
}
