export function SessionId(value: any): string {
  return String(value);
}

export function SessionSeq(value?: any): any {
  return value === undefined ? 0 : value;
}

export function SessionLogOffset(value?: any): any {
  return value === undefined ? 0 : value;
}

export function isSurfaceEvent(event: any): boolean {
  return Boolean(event && typeof event === "object");
}

export function deriveEventMessage(_event: any): any {
  return null;
}

export function interruptedTurnClosers(_events: any[]): any[] {
  return [];
}
