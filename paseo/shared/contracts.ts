import { defineRpc, defineSubscription } from "@getpaseo/plugin";
import { z } from "zod";

const row = z.object({
  id: z.string(),
  type: z.enum(["memory", "knowledge"]),
  project: z.string().nullable(),
  preview: z.string(),
  isRemote: z.boolean(),
});
export type Row = z.infer<typeof row>;

const list = z.object({ rows: z.array(row), older: z.number() });

const session = z.object({
  counts: z.object({ searches: z.number(), used: z.number(), stored: z.number() }),
  recalled: list,
  stored: list,
  server: z
    .object({
      storage: z.string().nullable(),
      isFallback: z.boolean(),
      isRetrievalDropped: z.boolean(),
      isSelfTestFailed: z.boolean(),
    })
    .nullable(),
  since: z.number().nullable(),
  turnEnds: z.number(),
  context: z.object({ used: z.number(), max: z.number() }).nullable(),
  pinsRevision: z.number(),
  tasks: z.array(z.object({ id: z.string(), subject: z.string(), status: z.enum(["pending", "in_progress", "completed"]) })),
});
export type Session = z.infer<typeof session>;

export const sessionWatch = defineSubscription({
  name: "session.watch",
  // `context: false` leaves the agent's context use unread, for a subscriber that does not show it
  input: z.object({ agentId: z.string(), context: z.boolean().optional() }),
  event: z.discriminatedUnion("type", [
    z.object({ type: z.literal("session"), session }),
    z.object({ type: z.literal("unavailable") }),
  ]),
});

const tokens = z.object({ in: z.number().nullable(), out: z.number().nullable() });

export const storeStatus = defineRpc({
  name: "store.status",
  input: z.object({ projectDir: z.string().nullable() }),
  output: z.object({
    engine: z.enum(["ready", "missing", "noFolder", "failed", "tooOld"]),
    version: z.string().nullable(),
    path: z.string().nullable(),
    at: z.number(),
    status: z
      .object({
        storage: z.string().nullable(),
        pins: z.object({ count: z.number(), tokens: z.number() }).nullable(),
        memory: z.object({ hot: z.number(), warm: z.number(), cold: z.number() }).nullable(),
        reembed: z.boolean().nullable(),
        update: z.string().nullable(),
        tokens: z
          .object({ today: tokens, week: tokens, month: tokens, countedAt: z.number().nullable() })
          .nullable(),
        sync: z
          .discriminatedUnion("joined", [
            z.object({ joined: z.literal(false) }),
            z.object({
              joined: z.literal(true),
              lastSuccess: z.number().nullable(),
              lastError: z.boolean(),
              intervalSeconds: z.number(),
              review: z.number().nullable(),
              blocked: z.number().nullable(),
            }),
          ])
          .nullable(),
      })
      .nullable(),
  }),
});

const tooOld = z.object({ state: z.literal("tooOld"), version: z.string().nullable() });

export const memoryPins = defineRpc({
  name: "memory.pins",
  input: z.object({}),
  output: z.discriminatedUnion("state", [
    z.object({ state: z.literal("ready"), rows: z.array(row), total: z.number() }),
    z.object({ state: z.enum(["missing", "noFolder", "failed", "unavailable"]) }),
    tooOld,
  ]),
});

export const memoryGet = defineRpc({
  name: "memory.get",
  input: z.object({ id: z.string() }),
  output: z.discriminatedUnion("state", [
    z.object({
      state: z.literal("shown"),
      type: z.enum(["memory", "knowledge"]),
      project: z.string().nullable(),
      text: z.string(),
    }),
    z.object({ state: z.enum(["gone", "unreadable", "missing", "noFolder"]) }),
    tooOld,
  ]),
});

const workRow = z.object({
  kind: z.enum(["issue", "pull"]),
  number: z.number(),
  title: z.string(),
  url: z.string(),
  person: z.string().nullable(),
  updatedAt: z.number().nullable(),
  state: z.string().nullable(),
  branch: z.string().nullable(),
});
export type WorkRow = z.infer<typeof workRow>;

const workList = z
  .object({ rows: z.array(workRow), more: z.object({ count: z.number().nullable(), href: z.string() }).nullable() })
  .nullable();
export type WorkList = z.infer<typeof workList>;

export const workLists = defineRpc({
  name: "work.lists",
  input: z.object({ projectDir: z.string(), mine: z.boolean() }),
  output: z.discriminatedUnion("state", [
    z.object({ state: z.literal("ready"), repo: z.string(), pulls: workList, issues: workList }),
    z.object({ state: z.enum(["noRepo", "noGit", "noGh", "signedOut", "noAccess", "failed", "off"]) }),
  ]),
});

// Why changes and search are off: the engine's refusal, or what kept it from being asked.
const off = z.object({ state: z.literal("off"), reason: z.string() });

export const memoryCheck = defineRpc({
  name: "memory.check",
  input: z.object({}),
  output: z.discriminatedUnion("state", [z.object({ state: z.literal("ready"), pinMaxChars: z.number() }), off]),
});

const found = row.extend({ note: z.string(), text: z.string().nullable() });
export type Found = z.infer<typeof found>;

export const memorySearch = defineRpc({
  name: "memory.search",
  input: z.object({ kind: z.enum(["memory", "knowledge"]), query: z.string().min(1) }),
  output: z.discriminatedUnion("state", [z.object({ state: z.literal("ready"), rows: z.array(found) }), off]),
});

const change = z.discriminatedUnion("do", [
  // `projectDir` null: everywhere
  z.object({ do: z.literal("add"), text: z.string().min(1), projectDir: z.string().nullable(), pin: z.boolean() }),
  z.object({ do: z.literal("edit"), id: z.string(), text: z.string().min(1) }),
  z.object({ do: z.enum(["forget", "pin", "unpin"]), id: z.string() }),
]);
export type Change = z.infer<typeof change>;

export const memoryChange = defineRpc({
  name: "memory.change",
  input: change,
  output: z.discriminatedUnion("state", [
    z.object({ state: z.literal("done") }),
    z.object({ state: z.literal("notDone"), message: z.string() }),
    off,
  ]),
});

// Why the sync state or what waits could not be read.
const unread = z.object({ state: z.enum(["tooOld", "missing", "noFolder", "failed"]) });
const waitingKind = z.enum(["new-pin", "pin-edit", "conflict", "held-delete", "held-back"]);

export const syncView = defineRpc({
  name: "sync.view",
  input: z.object({}),
  output: z.discriminatedUnion("state", [
    z.object({
      state: z.literal("ready"),
      isJoined: z.boolean(),
      note: z.string().nullable(),
      lines: z.array(z.string()),
      canSync: z.boolean(),
      isRunning: z.boolean(),
      ending: z.string().nullable(),
      waiting: z.number().nullable(),
      blocked: z.number().nullable(),
    }),
    unread,
  ]),
});

const waitingRow = z.object({
  key: z.string(),
  kind: waitingKind,
  id: z.string(),
  label: z.string(),
  preview: z.string().nullable(),
});
export type WaitingRow = z.infer<typeof waitingRow>;

const waitingSection = z.object({
  key: z.enum(["waiting", "held"]),
  title: z.string(),
  rows: z.array(waitingRow),
  range: z.string().nullable(),
  hasBack: z.boolean(),
  hasMore: z.boolean(),
});

export const syncList = defineRpc({
  name: "sync.list",
  input: z.object({ waiting: z.number().int().min(0), held: z.number().int().min(0) }),
  output: z.discriminatedUnion("state", [z.object({ state: z.literal("ready"), sections: z.array(waitingSection) }), unread]),
});

const itemButton = z.object({
  key: z.string(),
  label: z.string(),
  // what a second press is asked with, or null when one press answers
  confirm: z.object({ label: z.string(), warning: z.string() }).nullable(),
});
export type ItemButton = z.infer<typeof itemButton>;

export const syncItem = defineRpc({
  name: "sync.item",
  input: z.object({ kind: waitingKind, id: z.string() }),
  output: z.discriminatedUnion("state", [
    z.object({ state: z.literal("ready"), lines: z.array(z.string()), hash: z.string().nullable(), buttons: z.array(itemButton) }),
    unread,
  ]),
});

export const syncNow = defineRpc({
  name: "sync.now",
  input: z.object({}),
  output: z.discriminatedUnion("state", [z.object({ state: z.enum(["started", "running"]) }), off]),
});

export const syncAnswer = defineRpc({
  name: "sync.answer",
  input: z.object({
    kind: waitingKind,
    id: z.string(),
    action: z.string().regex(/^(approve|decline|keep|accept|restore|unblock|swap:\d+)$/),
    hash: z.string().nullable(),
  }),
  output: z.discriminatedUnion("state", [
    z.object({ state: z.literal("done") }),
    z.object({ state: z.literal("refused"), message: z.string() }),
    off,
  ]),
});

export const memoryDuplicates = defineRpc({
  name: "memory.duplicates",
  input: z.object({}),
  output: z.discriminatedUnion("state", [
    z.object({ state: z.literal("ready"), scanned: z.number(), scannable: z.number(), groups: z.array(z.array(row)) }),
    off,
  ]),
});
