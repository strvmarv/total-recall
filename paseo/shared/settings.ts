import { defineSettings } from "@getpaseo/plugin";
import { z } from "zod";

/**
 * The folders are empty by default: the engine that is found, and the store it uses by itself. An empty template is
 * the default one. Every field has a default, so settings saved before a field was added are still read.
 */
export const storeSettings = defineSettings({
  id: "store",
  scope: "host",
  version: 1,
  schema: z.object({
    installDir: z.string().default(""),
    dataDir: z.string().default(""),
    issues: z.boolean().default(true),
    pullRequests: z.boolean().default(true),
    issueTemplate: z.string().default(""),
    pullTemplate: z.string().default(""),
  }),
});
