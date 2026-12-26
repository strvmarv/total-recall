// hooks/panel/sync-draw.tsx — draws the Sync view from what sync-logic.js says. As now-draw.tsx, it
// takes the surface's elements and what the press does, and touches no mod API.
import type { Elements, RenderNode } from 'claude-code'
import { drawRule, insetOf } from './draw'

type Table = Pick<Elements['terminal'], 'Box' | 'Button' | 'Text'>

export type SyncModel = {
  // In the place of the sections: before the first read ends, or when there is nothing to show.
  notice: string | null
  sections: { key: string; title: string; note: string | null; lines: string[]; buttons: { key: string; label: string }[] }[]
}

// The styles are as drawStats's. Every line wraps: a command or a reason cut short could not be used.
export function drawSync(
  { Box, Button, Text }: Table,
  { notice, sections }: SyncModel,
  press: Record<'sync' | 'backfill' | 'embed' | 'off', () => unknown>,
  { isScrolling, isLined, width }: { isScrolling: boolean; isLined: boolean; width: number },
  // The review rows, which follow GIT SYNC.
  review: RenderNode | null = null,
) {
  const onPress: Record<string, () => unknown> = {
    'sync-now': press.sync, 'archive-backfill': press.backfill, 'archive-embed': press.embed, 'archive-off': press.off,
  }

  return (
    <Box flexDirection="column" {...(isScrolling ? { overflowY: 'scroll' as const } : {})}>
      {notice !== null && (
        <Box marginTop={1} {...insetOf(isLined)}>
          <Text dimColor wrap="wrap">{notice}</Text>
        </Box>
      )}
      {sections.map(({ key, title, note, lines, buttons }, index) => [
        <Box key={key} flexDirection="column" marginTop={1}>
          {index > 0 && drawRule({ Box, Text }, isLined, width)}
          <Box flexDirection="column" {...insetOf(isLined)}>
            <Box flexDirection="row" justifyContent="space-between" columnGap={1}>
              <Text bold>{title}</Text>
              {note !== null && <Text>{note}</Text>}
            </Box>
            {lines.map(line => <Text wrap="wrap">{line}</Text>)}
            {/* A box of its own keeps each button to its label's width. */}
            {buttons.length > 0 && (
              <Box flexDirection="row" flexWrap="wrap" columnGap={1}>
                {buttons.map(button => <Button key={button.key} label={button.label} onPress={onPress[button.key]!} />)}
              </Box>
            )}
          </Box>
        </Box>,
        key === 'git' ? review : null,
      ])}
    </Box>
  )
}
