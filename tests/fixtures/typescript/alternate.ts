import { definePlugin } from "../../../sdk/typescript/dsh-plugin.ts";

export default definePlugin({
  name: "test/typescript-minimal",
  inject: [],
}, (ctx) => {
  ctx.tools.register({
    name: "ts_alt",
    description: "Alternate compiled TypeScript tool for reload verification",
    parameters: {
      type: "object",
      properties: { text: { type: "string" } },
      required: ["text"],
    },
    execute: (args: any) => {
      return { text: "alt:" + args.text };
    },
  });
});
