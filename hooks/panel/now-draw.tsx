// hooks/panel/now-draw.tsx — draws the Now view from what now-logic.js says. As draw.tsx, it takes the
// surface's elements and what each press does, and touches no mod API.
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
        confirmLabel: string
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

// `isStyled` says the build takes a `plain` button: an older one draws each row framed. `isLined` and
// `width` are for the rule above each list after the first, as drawRule.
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
            {rows.map(({ key, id, label, project, open }) => (
              <Box key={key} flexDirection="column">
                {/* A box of its own keeps a button to its label's width. */}
                <Box flexDirection="row">
                  <Button
                    key={key}
                    label={label}
                    onPress={() => press.row(list, id)}
                    {...(isStyled ? { plain: true as const } : {})}
                  />
                </Box>
                {project !== null && (
                  <Box marginLeft={2}>
                    <Text dimColor wrap="truncate-end">{project}</Text>
                  </Box>
                )}
                {open !== null && (
                  <Box flexDirection="column">
                    <Text dimColor>{open.meta}</Text>
                    {open.text !== null && <Text wrap="wrap">{open.text}</Text>}
                    {open.notice !== null && <Text wrap="wrap">{open.notice}</Text>}
                    {open.buttons.length > 0 && (
                      <Box flexDirection="row" flexWrap="wrap" columnGap={1}>
                        {open.buttons.map(name => {
                          // The confirm is another button than Forget, so a press on an old drawing never confirms.
                          const buttonKey = name === 'confirm' ? 'confirm-forget' : name

                          return (
                            <Box key={buttonKey} flexShrink={0}>
                              <Button
                                key={buttonKey}
                                label={name === 'confirm' ? open.confirmLabel : LABELS[name]}
                                onPress={() => press.act(name, id)}
                              />
                            </Box>
                          )
                        })}
                      </Box>
                    )}
                  </Box>
                )}
              </Box>
            ))}
            {more !== null && <Text dimColor>{more}</Text>}
          </Box>
        </Box>
      ))}
    </Box>
  )
}
