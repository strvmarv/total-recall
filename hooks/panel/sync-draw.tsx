// hooks/panel/sync-draw.tsx — draws the Sync view from what sync-logic.js says. As now-draw.tsx, it
// takes the surface's elements and what the press does, and touches no mod API.
import type { Elements, RenderNode } from 'claude-code'
import { drawRule, insetOf } from './draw'

type Table = Pick<Elements['terminal'], 'Box' | 'Button' | 'Text'>

export type SyncModel = {
  // In the place of the sections: before the first read ends, or when there is nothing to show.
  notice: string | null
  sections: {
    key: string
    title: string
    note: string | null
    lines: string[]
    buttons: { key: string; label: string }[]
    // GIT SYNC's alone: the address field, on the desktop.
    form?: { value: string } | null
  }[]
}

export type SyncPress = {
  sync(): unknown
  type(address: string): unknown
  // `drawn` is what the field was drawn with, for a press with nothing typed.
  setup(kind: 'join' | 'start', drawn: string): unknown
  leave(isSecond: boolean): unknown
  backfill(): unknown
  embed(): unknown
  off(): unknown
}

// The styles are as drawStats's. Every line wraps: a command or a reason cut short could not be used.
export function drawSync(
  // `Input` is the desktop's alone, where a model has a form.
  { Box, Button, Input, Text }: Table & Partial<Pick<Elements['desktop'], 'Input'>>,
  { notice, sections }: SyncModel,
  press: SyncPress,
  { isScrolling, isLined, width }: { isScrolling: boolean; isLined: boolean; width: number },
  // The review rows, which follow GIT SYNC.
  review: RenderNode | null = null,
) {
  const onPress = (key: string, drawn: string): (() => unknown) => ({
    'sync-now': press.sync,
    'sync-join': () => press.setup('join', drawn),
    'sync-start': () => press.setup('start', drawn),
    'sync-leave': () => press.leave(false),
    'sync-leave-confirm': () => press.leave(true),
    'archive-backfill': press.backfill,
    'archive-embed': press.embed,
    'archive-off': press.off,
  })[key]!

  return (
    <Box flexDirection="column" {...(isScrolling ? { overflowY: 'scroll' as const } : {})}>
      {notice !== null && (
        <Box marginTop={1} {...insetOf(isLined)}>
          <Text dimColor wrap="wrap">{notice}</Text>
        </Box>
      )}
      {sections.map(({ key, title, note, lines, buttons, form = null }, index) => [
        <Box key={key} flexDirection="column" marginTop={1}>
          {index > 0 && drawRule({ Box, Text }, isLined, width)}
          <Box flexDirection="column" {...insetOf(isLined)}>
            <Box flexDirection="row" justifyContent="space-between" columnGap={1}>
              <Text bold>{title}</Text>
              {note !== null && <Text>{note}</Text>}
            </Box>
            {lines.map(line => <Text wrap="wrap">{line}</Text>)}
            {form !== null && Input !== undefined && (
              <Input
                key="sync-address"
                value={form.value}
                placeholder="repository address"
                submitLabel="join"
                onInput={press.type}
                onSubmit={value => {
                  press.type(value)
                  press.setup('join', value)
                }}
              />
            )}
            {/* A box of its own keeps each button to its label's width. */}
            {buttons.length > 0 && (
              <Box flexDirection="row" flexWrap="wrap" columnGap={1}>
                {buttons.map(button => (
                  <Box key={button.key} flexShrink={0}>
                    <Button key={button.key} label={button.label} onPress={onPress(button.key, form?.value ?? '')} />
                  </Box>
                ))}
              </Box>
            )}
          </Box>
        </Box>,
        key === 'git' ? review : null,
      ])}
    </Box>
  )
}
