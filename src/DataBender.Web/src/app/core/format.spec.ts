import { formatBytes, formatHex, formatPercent, formatSpan, formatStamp } from './format';

describe('mise en forme', () => {
  it('écrit les tailles en octets, Ko et Mo', () => {
    expect(formatBytes(512)).toBe('512\u00a0o');
    expect(formatBytes(1536)).toBe('1,5\u00a0Ko');
    expect(formatBytes(3.2 * 1024 * 1024)).toBe('3,2\u00a0Mo');
  });

  it('adapte la précision d’un instant à l’échelle visible', () => {
    // moins d'une seconde visible : en millisecondes
    expect(formatStamp(0.5, 10, 0.05)).toBe('5000\u00a0ms');
    // moins de vingt secondes : au millième
    expect(formatStamp(0.25, 10, 1)).toBe('2,500\u00a0s');
    // au-delà : au dixième
    expect(formatStamp(0.25, 100, 1)).toBe('25,0\u00a0s');
  });

  it('écrit la durée visible', () => {
    expect(formatSpan(0.085, 10)).toBe('850\u00a0ms');
    expect(formatSpan(0.42, 10)).toBe('4,20\u00a0s');
  });

  it('écrit les pourcentages et les octets en hexadécimal', () => {
    expect(formatPercent(15.278)).toBe('15,28\u00a0%');
    expect(formatHex(255)).toBe('0xFF');
    expect(formatHex(1)).toBe('0x01');
  });
});
