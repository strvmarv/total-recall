import { defineSettings } from "@getpaseo/plugin";
import { z } from "zod";

/** Both empty by default: the engine that is found, and the store it uses by itself. */
export const storeSettings = defineSettings({
  id: "store",
  scope: "host",
  version: 1,
  schema: z.object({ installDir: z.string().default(""), dataDir: z.string().default("") }),
});
