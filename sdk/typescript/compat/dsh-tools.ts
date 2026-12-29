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
