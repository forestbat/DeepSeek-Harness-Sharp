import { createRequire } from "node:module";
import { defineTool } from "@deepseek-ai/dsh-tools";

const topLevel = await Promise.resolve("tla");

export const inject = [];

export function apply(ctx) {
  ctx.tools.register(defineTool({
    name: "node_features",
    description: "Exercise node:module, import.meta, dynamic import and top-level await",
    parameters: {},
    output: {
      schema: {
        type: "object",
        additionalProperties: false,
        properties: { text: { type: "string" } },
      },
      render: (_args, value) => [{ type: "text", text: value.text }],
    },
    async execute() {
      const dynamic = await import("./helper.mjs");
      return {
        text: [
          topLevel,
          typeof createRequire,
          typeof import.meta.url,
          String(import.meta.url).length > 0,
          dynamic.value,
        ].join("|"),
      };
    },
  }));
}
