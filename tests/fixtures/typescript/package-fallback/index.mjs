import { defineTool } from "@deepseek-ai/dsh-tools";

export function apply(ctx) {
  ctx.tools.register(defineTool({
    name: "fallback_echo",
    description: "Echo through a non-hosted $Program.Main fallback plugin",
    parameters: {
      text: { type: "string", required: true },
    },
    output: {
      schema: {
        type: "object",
        additionalProperties: false,
        properties: { text: { type: "string" } },
      },
      render: (_args, value) => [{ type: "text", text: value.text }],
    },
    execute: (args) => ({ text: "fallback:" + args.text }),
  }));
}
