export class SettingsNamespace {
  value?: string;

  constructor(value?: string) {
    this.value = value;
  }
}

export class SettingsConflictError {
  name: string;
  message: string;
  code: string;
  expected?: number;
  actual?: number;

  constructor(message: string, expected?: number, actual?: number) {
    this.name = "SettingsConflictError";
    this.message = message;
    this.code = "SETTINGS_CONFLICT";
    if (expected !== undefined) {
      this.expected = expected;
    }
    if (actual !== undefined) {
      this.actual = actual;
    }
  }
}

export function settingsNamespace(value: any): string {
  return String(value);
}
