// hooks/panel/draw.tsx — draws the sidebar pane from what logic.js says. It takes the surface's
// elements and what each button does from register.tsx, and touches no mod API.
import type { Elements } from 'claude-code'

type CardTable = Pick<Elements['terminal'], 'Box' | 'Button' | 'Text'>
type Table = CardTable & Pick<Elements['terminal'], 'Link'>
type Press = () => unknown

export type SidebarModel = {
  statusLine: { text: string; checked: string | null }
  sections: {
    key: string
    title: string
    note: string | null
    // A button or a link among the rows is drawn in its place.
    rows: (string | { button: 'review' } | { link: { label: string; href: string } })[]
    button: 'compact' | 'clear' | 'sync' | null
  }[]
}

const LABELS = { compact: 'Compact', clear: 'Clear', sync: 'Sync now', review: 'Review' }

// The header and the status line stay put; the sections scroll beneath them, where `isScrolling`
// says the build takes a box that scrolls.
export function drawSidebar(
  { Box, Button, Link, Text }: Table,
  { statusLine, sections }: SidebarModel,
  press: { bar: Press; hide: Press; compact: Press; clear: Press; sync: Press; review: Press },
  isScrolling: boolean,
) {
  // A box of its own keeps a button to its label's width.
  const buttonRow = (key: keyof typeof LABELS) => (
    <Box flexDirection="row">
      <Button key={key} label={LABELS[key]} onPress={press[key]} />
    </Box>
  )

  return (
    <Box flexDirection="column">
      <Box flexDirection="row" columnGap={2}>
        <Button key="bar" label="Bar" onPress={press.bar} />
        <Button key="hide" label="Hide" onPress={press.hide} />
      </Box>
      <Box flexDirection="row" flexWrap="wrap" justifyContent="space-between" columnGap={2} marginTop={1}>
        {/* It wraps: a long storage name must not cut the sync state that follows it. */}
        <Text wrap="wrap">{statusLine.text}</Text>
        {statusLine.checked !== null && <Text dimColor>{statusLine.checked}</Text>}
      </Box>
      <Box flexDirection="column" {...(isScrolling ? { overflowY: 'scroll' as const } : {})}>
        {sections.map(({ key, title, note, rows, button }) => (
          <Box key={key} flexDirection="column" marginTop={1}>
            <Box flexDirection="row" justifyContent="space-between" columnGap={1}>
              <Text bold>{title}</Text>
              {note !== null && <Text>{note}</Text>}
            </Box>
            {rows.map(row => {
              if (typeof row === 'string') return <Text wrap="truncate-end">{row}</Text>
              // The label is already cut to the pane; the Text keeps a link to one line.
              if ('link' in row) {
                return (
                  <Text wrap="truncate-end">
                    <Link href={row.link.href}>{row.link.label}</Link>
                  </Text>
                )
              }

              return buttonRow(row.button)
            })}
            {button !== null && buttonRow(button)}
          </Box>
        ))}
      </Box>
    </Box>
  )
}

// The pane's whole content the first time it docks.
export function drawCard(
  { Box, Button, Text }: CardTable,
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
