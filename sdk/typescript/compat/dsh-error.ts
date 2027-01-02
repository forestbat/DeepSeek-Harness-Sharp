export class HarnessError {
  name: string;
  message: string;
  code?: string;

  constructor(message: string, code?: string) {
    this.name = "HarnessError";
    this.message = message;
    this.code = code;
  }
}
