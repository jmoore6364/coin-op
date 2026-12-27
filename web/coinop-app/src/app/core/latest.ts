/**
 * Keeps only the newest of overlapping loads. Each load takes a ticket from start(); the ticket
 * stays current until the next load starts. Check it after every await and drop the answer when
 * it is stale, so an older player's or month's data never lands after a newer one.
 */
export class LatestRequest {
  private last = 0;

  /** Starts a load. The returned check is true while no later load has started. */
  start(): () => boolean {
    const ticket = ++this.last;
    return () => ticket === this.last;
  }
}
