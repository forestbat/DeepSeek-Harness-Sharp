export class WebError {
  name: string;
  message: string;
  status?: number;

  constructor(message: string, status?: number) {
    this.name = "WebError";
    this.message = message;
    this.status = status;
  }
}
