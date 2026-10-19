import { MIN_HZ, SLIDER_MAX, formatHz, hzToPosition, sliderToHz } from './frequency-scale';

describe('échelle des fréquences', () => {
  it('couvre de 20 Hz à Nyquist', () => {
    expect(sliderToHz(0, 22050)).toBeCloseTo(MIN_HZ);
    expect(sliderToHz(SLIDER_MAX, 22050)).toBeCloseTo(22050);
  });

  it('donne la même largeur à chaque octave', () => {
    // à mi-course : la moyenne géométrique, pas la moyenne arithmétique
    expect(sliderToHz(SLIDER_MAX / 2, 20000)).toBeCloseTo(Math.sqrt(20 * 20000));
  });

  it('place une fréquence sur l’axe du spectre, à l’inverse du curseur', () => {
    const hz = sliderToHz(370, 22050);
    expect(hzToPosition(hz, 22050)).toBeCloseTo(0.37);
    expect(hzToPosition(5, 22050)).toBe(0);
    expect(hzToPosition(1e6, 22050)).toBe(1);
  });

  it('écrit les fréquences à la française', () => {
    expect(formatHz(440)).toBe('440\u00a0Hz');
    expect(formatHz(2500)).toBe('2,5\u00a0kHz');
    expect(formatHz(22050)).toBe('22,1\u00a0kHz');
  });
});
