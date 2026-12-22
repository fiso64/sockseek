import { daemonHttp } from '../api/http';

/** Cache code, not mounted state. Browsers can cache import failures until reload, so the code is asked for once the daemon answers. */
export class ViewLoader<T> {
  component = $state.raw<T>();
  failed = $state(false);
  private loading: Promise<void> | undefined;

  /** `waits`: false where the daemon has only just answered. */
  constructor(private readonly importView: () => Promise<{ default: T }>, private readonly waits = true) {}

  load(): Promise<void> {
    return this.loading ??= (this.waits ? daemonHttp.get('/server/info').catch(() => {}) : Promise.resolve())
      .then(() => this.importView())
      .then(module => { this.component = module.default; })
      .catch(() => { this.failed = true; });
  }
}
