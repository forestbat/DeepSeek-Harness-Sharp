export class TypertRemoteService {
  name?: string;

  constructor(name?: string) {
    this.name = name;
  }
}

export class Remote {
  constructor(_options?: any) {}
}

export class RemoteError {
  name: string;
  message: string;
  code?: string;

  constructor(message: string, code?: string) {
    this.name = "RemoteError";
    this.message = message;
    this.code = code;
  }
}

export function principalOf(value: any): any {
  return value;
}
