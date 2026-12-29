export function deepFreeze(value: any): any {
  return value;
}

export function assertNever(value: any): void {
  throw new Error("unexpected value: " + String(value));
}
