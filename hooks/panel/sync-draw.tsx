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
    button: boolean
    // GIT SYNC's alone: the address field, on the desktop, and `Leave` or its confirm.
    form?: { value: string } | null
    leave?: 'leave' | 'confirm' | null
  }[]
}

export type SyncPress = {
  sync(): unknown
  type(address: string): unknown
  // `drawn` is what the field was drawn with, for a press with nothing typed.
  setup(kind: 'join' | 'start', drawn: string): unknown
  leave(isSecond: boolean): unknown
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
  // A box of its own keeps a button to its label's width.
  const button = (key: string, label: string, onPress: () => unknown) => (
    <Box key={key} flexShrink={0}>
      <Button key={key} label={label} onPress={onPress} />
    </Box>
  )

  return (
    <Box flexDirection="column" {...(isScrolling ? { overflowY: 'scroll' as const } : {})}>
      {notice !== null && (
        <Box marginTop={1} {...insetOf(isLined)}>
          <Text dimColor wrap="wrap">{notice}</Text>
        </Box>
      )}
      {sections.map(({ key, title, note, lines, button: hasSync, form = null, leave = null }, index) => [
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
            {(hasSync || form !== null || leave !== null) && (
              <Box flexDirection="row" flexWrap="wrap" columnGap={1}>
                {hasSync && button('sync-now', 'Sync now', press.sync)}
                {form !== null && button('sync-join', 'Join', () => press.setup('join', form.value))}
                {form !== null && button('sync-start', 'Start new (empty repository)', () => press.setup('start', form.value))}
                {leave === 'leave' && button('sync-leave', 'Leave', () => press.leave(false))}
                {leave === 'confirm' && button('sync-leave-confirm', 'Confirm leave', () => press.leave(true))}
              </Box>
            )}
          </Box>
        </Box>,
        key === 'git' ? review : null,
      ])}
    </Box>
  )
}
