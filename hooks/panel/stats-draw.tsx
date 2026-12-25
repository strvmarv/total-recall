// hooks/panel/stats-draw.tsx — draws the Stats view from what stats-logic.js says. As now-draw.tsx, it
// takes the surface's elements and what each press does, and touches no mod API.
import type { Elements, RenderNode } from 'claude-code'
import type { ListKey, StatsModel } from '../../types'
import { drawRule, insetOf } from './draw'
import { drawRow } from './now-draw'
import type { RowButton } from './now-draw'

type Table = Pick<Elements['terminal'], 'Box' | 'Button' | 'Text'>

export type StatsPress = {
  scan(): unknown
  row(list: ListKey, id: string): unknown
  act(name: RowButton, id: string): unknown
}

// The styles are as drawNow's. The rule is above each section after the first one drawn.
export function drawStats(
  { Box, Button, Text }: Table,
  { storage, activity, payoff, dups }: StatsModel,
  press: StatsPress,
  { isScrolling, isStyled, isLined, width }: { isScrolling: boolean; isStyled: boolean; isLined: boolean; width: number },
) {
  const said = (text: string) => <Text dimColor wrap="wrap">{text}</Text>
  const lines = (all: string[], wrap: 'wrap' | 'truncate-end') => (
    <Box flexDirection="column">{all.map(line => <Text wrap={wrap}>{line}</Text>)}</Box>
  )
  const section = (title: string, isFirst: boolean, body: RenderNode) => (
    <Box key={title} flexDirection="column" marginTop={1}>
      {!isFirst && drawRule({ Box, Text }, isLined, width)}
      <Box flexDirection="column" {...insetOf(isLined)}>
        <Text bold>{title}</Text>
        {body}
      </Box>
    </Box>
  )

  return (
    <Box flexDirection="column" {...(isScrolling ? { overflowY: 'scroll' as const } : {})}>
      {section('STORAGE', true, lines(storage, 'wrap'))}
      {/* A sparkline wrapped would not read as one. */}
      {activity !== null && section('LAST 14 DAYS', false, lines(activity, 'truncate-end'))}
      {section('PAYOFF', false, lines(payoff, 'wrap'))}
      {section('NEAR-DUPLICATES', false, (
        <Box flexDirection="column">
          {/* A box of its own keeps the button to its label's width. */}
          {dups.button && (
            <Box flexDirection="row">
              <Button key="scan" label="Look for duplicates" onPress={press.scan} />
            </Box>
          )}
          {dups.notices.map(said)}
          {dups.groups.map(({ rows, more }) => (
            <Box key={`group:${rows[0]?.id}`} flexDirection="column" marginTop={1}>
              {rows.map(row => drawRow({ Box, Button, Text }, row, row.isPinned ? 'pinned' : null, {
                row: () => press.row('duplicates', row.id), act: name => press.act(name, row.id),
              }, isStyled))}
              {more !== null && said(more)}
            </Box>
          ))}
          {dups.more !== null && <Box marginTop={1}>{said(dups.more)}</Box>}
        </Box>
      ))}
    </Box>
  )
}
