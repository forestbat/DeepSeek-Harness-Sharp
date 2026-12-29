import { defineTool } from "../dsh-plugin.ts";

export { defineTool };

export class ToolArgsError {
  name: string;
  message: string;
  violations: string[];

  constructor(violations: string[]) {
    this.name = "ToolArgsError";
    this.message = "invalid arguments: " + violations.join("; ");
    this.violations = violations;
  }
}

export function validateJsonSchemaValue(_schema: any, _value: any, _path?: string): string[] {
  return [];
}

export function projectToolSchema(definition: any, _full?: boolean): any {
  return {
    name: definition && definition.name ? definition.name : "",
    description: definition && definition.description ? definition.description : "",
    parameters: definition && definition.parameters ? definition.parameters : {},
  };
}

export class ToolContextUnavailableError {
  name: string;
  message: string;

  constructor(message?: string) {
    this.name = "ToolContextUnavailableError";
    this.message = message ?? "tool context is unavailable";
  }
}

export class ToolNotFoundError {
  name: string;
  message: string;

  constructor(name?: string) {
    this.name = "ToolNotFoundError";
    this.message = "tool not found: " + String(name ?? "");
  }
}
