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

export class LlmError {
  name: string;
  message: string;
  code?: string;

  constructor(message: string, code?: string) {
    this.name = "LlmError";
    this.message = message;
    this.code = code;
  }
}

export class BlockAssembler {
  push(_block: any): void {}
  blocks(): any[] { return []; }
}

export const ReasoningEffortId = {
  Off: "off",
  Low: "low",
  Medium: "medium",
  High: "high",
};

export const CONTEXT_WINDOW_EXCEEDED_CODE = "CONTEXT_WINDOW_EXCEEDED";

export function createUserMessage(content: any): any {
  return { role: "user", content: content };
}

export function createDeveloperMessage(content: any): any {
  return { role: "developer", content: content };
}

export function resolveRetryPolicy(policy: any): any {
  return policy;
}

export function boundContextSummary(value: any): any {
  return value;
}
