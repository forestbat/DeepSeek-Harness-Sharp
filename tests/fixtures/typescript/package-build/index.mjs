import { defineTool } from "@deepseek-ai/dsh-tools";
import z from "@deepseek-ai/schemastery";
import { Service } from "@deepseek-ai/cordis";
import { createUserMessage } from "@deepseek-ai/dsh-llm";
import { existsSync } from "node:fs";

export const inject = [];
export const Config = z.object({
  prefix: z.string().default("schema").description("Reply prefix"),
  flags: z.object({ loud: z.boolean().default(true) }),
});

export function apply(ctx, config) {
  const unused = Service;
  void unused;
  void existsSync;
  void createUserMessage;
  const prefix = config && config.prefix ? String(config.prefix) : "missing";
  ctx.effect(() => ctx.systemPrompt.section({
    name: "test:built-ts-plugin",
    text: "Built TS prompt: " + prefix,
  }));
  ctx.tools.register(defineTool({
    name: "built_echo",
    description: "Echo through the built TypeScript package",
    parameters: { text: { type: "string", required: true } },
    output: {
      schema: {
        type: "object",
        additionalProperties: false,
        properties: { text: { type: "string" } },
      },
      render: (_args, value) => [{ type: "text", text: value.text }],
    },
    async execute(args) {
      return { text: prefix + ":" + args.text };
    },
  }));
}
