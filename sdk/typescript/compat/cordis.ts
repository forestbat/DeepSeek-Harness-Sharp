export class Service {
  ctx: any;
  name?: string;

  constructor(ctx: any, name?: string) {
    this.ctx = ctx;
    this.name = name;
    if (name && ctx && typeof ctx.provide === "function") {
      ctx.provide(name, this);
    }
  }
}

export class Context {}

export function inject(..._args: any[]): any {
  return undefined;
}
