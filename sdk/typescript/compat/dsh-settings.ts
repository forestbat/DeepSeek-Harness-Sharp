export class SettingsNamespace {
  value?: string;

  constructor(value?: string) {
    this.value = value;
  }
}

export class SettingsConflictError {
  name: string;
  message: string;

  constructor(message: string) {
    this.name = "SettingsConflictError";
    this.message = message;
  }
}
