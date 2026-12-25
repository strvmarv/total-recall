// hooks/panel/now-draw.tsx — draws the Now view from what now-logic.js says. As draw.tsx, it takes the
// surface's elements and what each press does, and touches no mod API. stats-draw.tsx draws its rows too.
import type { Elements } from 'claude-code'
import type { ListKey } from '../../types'
import { drawRule, insetOf } from './draw'

type Table = Pick<Elements['terminal'], 'Box' | 'Button' | 'Text'>

export type RowButton = 'pin' | 'unpin' | 'forget' | 'confirm'

export type NowModel = {
  lists: {
    key: ListKey
    title: string
    // Said under the title: that the list is empty, or why it has no rows.
    notice: string | null
    rows: {
      key: string
      id: string
      label: string
      // Named under the line, where the list spans projects.
      project: string | null
      open: {
        meta: string
        text: string | null
        notice: string | null
        buttons: RowButton[]
        confirm: { warning: string | null; button: string }
      } | null
    }[]
    // How many the list leaves out.
    more: string | null
  }[]
}

export type NowPress = {
  row(list: ListKey, id: string): unknown
  act(name: RowButton, id: string): unknown
}

const LABELS = { pin: 'Pin', unpin: 'Unpin', forget: 'Forget' }

type Row = NowModel['lists'][number]['rows'][number]

/**
 * One row, a dim `note` under it or null, and what it opens to. `isStyled` says the build takes a
 * `plain` button: an older one draws the row framed.
 */
export function drawRow(
  { Box, Button, Text }: Table,
  { key, label, open }: Pick<Row, 'key' | 'label' | 'open'>,
  note: string | null,
  press: { row(): unknown; act(name: RowButton): unknown },
  isStyled: boolean,
) {
  return (
    <Box key={key} flexDirection="column">
      {/* A box of its own keeps a button to its label's width. */}
      <Box flexDirection="row">
        <Button
          key={key}
          label={label}
          onPress={press.row}
          {...(isStyled ? { plain: true as const } : {})}
        />
      </Box>
      {note !== null && (
        <Box marginLeft={2}>
          <Text dimColor wrap="truncate-end">{note}</Text>
        </Box>
      )}
      {open !== null && (
        <Box flexDirection="column">
          <Text dimColor>{open.meta}</Text>
          {open.text !== null && <Text wrap="wrap">{open.text}</Text>}
          {open.notice !== null && <Text wrap="wrap">{open.notice}</Text>}
          {open.buttons.includes('confirm-forget') && open.confirm.warning !== null && <Text wrap="wrap">{open.confirm.warning}</Text>}
          {open.buttons.length > 0 && (
            <Box flexDirection="row" flexWrap="wrap" columnGap={1}>
              {open.buttons.map(name => {
                // The confirm is another button than Forget, so a press on an old drawing never confirms.
                const buttonKey = name === 'confirm' ? 'confirm-forget' : name

                return (
                  <Box key={buttonKey} flexShrink={0}>
                    <Button
                      key={buttonKey}
                      label={name === 'confirm' ? open.confirm.button : LABELS[name]}
                      onPress={() => press.act(name)}
                    />
                  </Box>
                )
              })}
            </Box>
          )}
        </Box>
      )}
    </Box>
  )
}

// `isStyled` is as in drawRow; `isLined` and `width` are for the rule above each list after the first,
// as drawRule.
export function drawNow(
  { Box, Button, Text }: Table,
  { lists }: NowModel,
  press: NowPress,
  { isScrolling, isStyled, isLined, width }: { isScrolling: boolean; isStyled: boolean; isLined: boolean; width: number },
) {
  return (
    <Box flexDirection="column" {...(isScrolling ? { overflowY: 'scroll' as const } : {})}>
      {lists.map(({ key: list, title, notice, rows, more }) => (
        <Box key={list} flexDirection="column" marginTop={1}>
          {list !== 'recalled' && drawRule({ Box, Text }, isLined, width)}
          <Box flexDirection="column" {...insetOf(isLined)}>
            <Text bold>{title}</Text>
            {notice !== null && <Text dimColor>{notice}</Text>}
            {rows.map(row => drawRow({ Box, Button, Text }, row, row.project, {
              row: () => press.row(list, row.id), act: name => press.act(name, row.id),
            }, isStyled))}
            {more !== null && <Text dimColor>{more}</Text>}
          </Box>
        </Box>
      ))}
    </Box>
  )
}
