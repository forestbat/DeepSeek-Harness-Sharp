export class HarnessError {
  name: string;
  message: string;
  code?: string;

  constructor(message: string, code?: string) {
    this.name = "HarnessError";
    this.message = message;
    if (code !== undefined) {
      this.code = code;
    }
  }
}

export class LlmError {
  name: string;
  message: string;
  code?: string;

  constructor(message: string, code?: string) {
    this.name = "LlmError";
    this.message = message;
    if (code !== undefined) {
      this.code = code;
    }
  }
}

export class LlmAdapter {
  name: string;
  constructor(name?: string) {
    this.name = name ?? "";
  }
}

export class LlmFailure {
  message: string;
  code?: string;

  constructor(message: string, code?: string) {
    this.message = message;
    if (code !== undefined) {
      this.code = code;
    }
  }
}

export class TokenUsage {
  input?: number;
  output?: number;
  total?: number;
  cacheRead?: number;
  cacheWrite?: number;
}

export class StreamChunk {
  kind?: string;
  text?: string;
}

export class LlmResolvedModelInfo {
  contextWindow?: number;
  maxOutputTokens?: number;
  modalities?: any;
}

export class BlockAssembler {
  push(_block: any): void {}
  blocks(): any[] { return []; }
}

export function ReasoningEffortId(value: any): string {
  return String(value);
}

export const CONTEXT_WINDOW_EXCEEDED_CODE = "CONTEXT_WINDOW_EXCEEDED";

export const RetryPolicySchema: any = {
  "~standard": {
    validate: (value: any): any => ({ value: value }),
  },
};

function makeMessageId(prefix: string): string {
  return prefix + "-" + String(Date.now()) + "-" + String(Math.floor(Math.random() * 1000000000));
}

function normalizeMessageContent(content: any): any[] {
  if (Array.isArray(content)) {
    return content;
  }
  return [{ type: "text", text: String(content === undefined || content === null ? "" : content) }];
}

export function createUserMessage(content: any, source?: any): any {
  if (content && typeof content === "object" && !Array.isArray(content) && content.content !== undefined) {
    const message: any = JSON.parse("{}");
    const keys = Object.keys(content);
    for (let index = 0; index < keys.length; index++) {
      message[keys[index]] = content[keys[index]];
    }
    if (message.id === undefined) {
      message.id = makeMessageId("user");
    }
    if (message.role === undefined) {
      message.role = "user";
    }
    if (message.source === undefined) {
      message.source = source !== undefined ? source : { kind: "user" };
    }
    return message;
  }
  return {
    id: makeMessageId("user"),
    role: "user",
    content: normalizeMessageContent(content),
    source: source !== undefined ? source : { kind: "user" },
  };
}

export function createDeveloperMessage(content: any, source?: any): any {
  if (content && typeof content === "object" && !Array.isArray(content) && content.content !== undefined) {
    const message: any = JSON.parse("{}");
    const keys = Object.keys(content);
    for (let index = 0; index < keys.length; index++) {
      message[keys[index]] = content[keys[index]];
    }
    if (message.id === undefined) {
      message.id = makeMessageId("dev");
    }
    if (message.role === undefined) {
      message.role = "developer";
    }
    if (message.source === undefined) {
      message.source = source !== undefined ? source : { kind: "plugin", plugin: "developer" };
    }
    return message;
  }
  return {
    id: makeMessageId("dev"),
    role: "developer",
    content: normalizeMessageContent(content),
    source: source !== undefined ? source : { kind: "plugin", plugin: "developer" },
  };
}

export function resolveRetryPolicy(policy: any): any {
  return policy;
}

export function boundContextSummary(value: any): any {
  return value;
}

export function attributionHeaders(_a?: any, _b?: any, _c?: any): any {
  return {};
}

export function ToolCallId(value: any): string {
  return String(value);
}

export function textOnlyImageText(value?: any): string {
  return String(value === undefined || value === null ? "" : value);
}

export function fileHandleText(value?: any): string {
  return String(value === undefined || value === null ? "" : value);
}

export function isQuotaExceededError(error: any): boolean {
  const code = error && error.code ? String(error.code) : "";
  return code.indexOf("QUOTA") >= 0 || code.indexOf("quota") >= 0;
}

export function isContextWindowExceededError(error: any): boolean {
  const code = error && error.code ? String(error.code) : "";
  return code === CONTEXT_WINDOW_EXCEEDED_CODE || code === "CONTEXT_WINDOW_EXCEEDED" || code === "context_window_exceeded";
}
