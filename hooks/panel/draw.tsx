// hooks/panel/draw.tsx — draws the sidebar pane from what logic.js says. It takes the surface's
// elements and what each button does from register.tsx, and touches no mod API.
import type { Elements } from 'claude-code'

type Table = Pick<Elements['terminal'], 'Box' | 'Button' | 'Text'>
type Press = () => unknown

export type SidebarModel = {
  statusLine: { text: string; checked: string | null }
  sections: {
    key: string
    title: string
    note: string | null
    rows: string[]
    button: 'compact' | 'clear' | null
  }[]
}

const LABELS = { compact: 'Compact', clear: 'Clear' }

// The header and the status line stay put; the sections scroll beneath them.
export function drawSidebar(
  { Box, Button, Text }: Table,
  { statusLine, sections }: SidebarModel,
  press: { bar: Press; hide: Press; compact: Press; clear: Press },
) {
  return (
    <Box flexDirection="column">
      <Box flexDirection="row" columnGap={2}>
        <Button key="bar" label="Bar" onPress={press.bar} />
        <Button key="hide" label="Hide" onPress={press.hide} />
      </Box>
      <Box flexDirection="row" flexWrap="wrap" justifyContent="space-between" columnGap={2} marginTop={1}>
        <Text wrap="truncate-end">{statusLine.text}</Text>
        {statusLine.checked !== null && <Text dimColor>{statusLine.checked}</Text>}
      </Box>
      <Box flexDirection="column" overflowY="scroll">
        {sections.map(({ key, title, note, rows, button }) => (
          <Box key={key} flexDirection="column" marginTop={1}>
            <Box flexDirection="row" justifyContent="space-between" columnGap={1}>
              <Text bold>{title}</Text>
              {note !== null && <Text>{note}</Text>}
            </Box>
            {rows.map(row => (
              <Text wrap="truncate-end">{row}</Text>
            ))}
            {button !== null && (
              <Box flexDirection="row">
                <Button key={button} label={LABELS[button]} onPress={press[button]} />
              </Box>
            )}
          </Box>
        ))}
      </Box>
    </Box>
  )
}

// The pane's whole content the first time it docks.
export function drawCard(
  { Box, Button, Text }: Table,
  [title, ...paragraphs]: string[],
  press: { gotIt: Press; bar: Press },
) {
  return (
    <Box flexDirection="column">
      <Text bold>{`● ${title}`}</Text>
      {paragraphs.map(paragraph => (
        <Box marginTop={1}>
          <Text>{paragraph}</Text>
        </Box>
      ))}
      <Box flexDirection="row" columnGap={2} marginTop={1}>
        <Button key="got-it" label="Got it" onPress={press.gotIt} />
        <Button key="bar" label="Bar" onPress={press.bar} />
      </Box>
    </Box>
  )
}
