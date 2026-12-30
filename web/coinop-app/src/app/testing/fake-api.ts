/** Test double for Api: answers by API function, and lets a test hold an answer back to resolve it late. */
export class FakeApi {
  private readonly handlers = new Map<unknown, (params: any) => Promise<unknown>>();
  readonly calls: { fn: unknown; params: any }[] = [];

  on(fn: unknown, handler: (params: any) => unknown): this {
    this.handlers.set(fn, (params) => Promise.resolve(handler(params)));
    return this;
  }

  invoke(fn: unknown, params?: unknown): Promise<unknown> {
    this.calls.push({ fn, params });
    const handler = this.handlers.get(fn);
    // Anything a test did not set up never answers.
    return handler ? handler(params) : new Promise(() => undefined);
  }

  /** As invoke; the handler answers with the whole response ({ body, headers }) for code that reads headers. */
  invoke$Response(fn: unknown, params?: unknown): Promise<unknown> {
    return this.invoke(fn, params);
  }
}

export interface Deferred<T> {
  promise: Promise<T>;
  resolve(value: T): void;
  reject(reason?: unknown): void;
}

export function deferred<T>(): Deferred<T> {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

/** Lets pending promise callbacks run. */
export function settle(): Promise<void> {
  return new Promise((r) => setTimeout(r));
}
