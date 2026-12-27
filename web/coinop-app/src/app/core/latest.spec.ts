import { LatestRequest } from './latest';

describe('LatestRequest', () => {
  it('keeps a load current until the next one starts', () => {
    const loads = new LatestRequest();
    const first = loads.start();
    expect(first()).toBe(true);

    const second = loads.start();
    expect(first()).toBe(false);
    expect(second()).toBe(true);
  });

  it('keeps separate guards apart', () => {
    const a = new LatestRequest();
    const b = new LatestRequest();
    const fromA = a.start();
    b.start();
    expect(fromA()).toBe(true);
  });
});
