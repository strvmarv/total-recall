// hooks/panel/draw.tsx — draws the sidebar pane from what logic.js says. It takes the surface's
// elements and what each button does from register.tsx, and touches no mod API.
import type { Elements, RenderNode } from 'claude-code'

type CardTable = Pick<Elements['terminal'], 'Box' | 'Button' | 'Text'>
type Table = CardTable & Pick<Elements['terminal'], 'Link' | 'Progress'>
type Press = () => unknown

/**
 * The view tabs at the top, and what the Now view draws in the place of the sections, or null.
 * `width` is the pane's columns, and `bars` the usage bars over the commands.
 */
export type SidebarViews = {
  current: 'overview' | 'now'
  width: number
  press: { overview: Press; now: Press }
  body: RenderNode | null
  bars: { label: string; percent: number; text: string; color: string }[]
}

type BarButton = 'bar' | 'compact' | 'hide' | 'review' | 'sync'

export type SidebarModel = {
  statusLine: { text: string; checked: string | null }
  // The command buttons, those that apply, in the terminal's order.
  buttons: BarButton[]
  sections: {
    key: string
    title: string
    note: string | null
    // A link among the rows is drawn in its place, and a row with `gapAbove` has a blank line above it.
    rows: (string | { link: { label: string; href: string } } | { text: string; gapAbove: true })[]
    // Only the tasks' Clear: it empties the list it sits under.
    button: 'clear' | null
  }[]
}

const LABELS = { bar: 'Bar', compact: 'Compact', hide: 'Hide', review: 'Review', sync: 'Sync', clear: 'Clear' }
const VIEWS = [['overview', 'Overview'], ['now', 'Now']] as const
// The desktop's Overview says what each does, the actions before the two that change what is shown.
const DESKTOP_COMMANDS = [
  ['sync', 'Sync now'],
  ['compact', 'Compact hot tier'],
  ['review', 'Review sync items'],
  ['bar', 'Show as bar'],
  ['hide', 'Hide panel'],
] as const

// The header and the status line stay put; the sections scroll beneath them, where `isScrolling`
// says the build takes a box that scrolls. `views` is null where there is only this one view, and the
// commands are then in the header. With views the header is their tabs, and the commands follow the
// last section of the Overview.
export function drawSidebar(
  { Box, Button, Link, Progress, Text }: Table,
  { statusLine, buttons, sections }: SidebarModel,
  press: { bar: Press; hide: Press; compact: Press; clear: Press; sync: Press; review: Press },
  isScrolling: boolean,
  views: SidebarViews | null = null,
) {
  // A box of its own keeps a button to its label's width.
  const buttonRow = (key: 'clear') => (
    <Box flexDirection="row">
      <Button key={key} label={LABELS[key]} onPress={press[key]} />
    </Box>
  )

  // `plain` and `variant` are kept to the builds that take a box that scrolls: whether an older one
  // takes them is not known, and a refused prop leaves the pane empty.
  const isStyled = views !== null && isScrolling

  // A button keeps its width, so the row wraps rather than cutting or squeezing a label.
  const commandRow = (commands: readonly (readonly [BarButton, string])[]) => (
    <Box flexDirection="row" flexWrap="wrap" columnGap={views === null ? 1 : 2}>
      {commands.map(([key, label]) => (
        <Box key={key} flexShrink={0}>
          <Button key={key} label={label} onPress={press[key]} {...(isStyled ? { plain: true as const } : {})} />
        </Box>
      ))}
    </Box>
  )
  const viewButtons = views !== null && (
    <Box flexDirection="row" flexWrap="wrap" columnGap={1}>
      {VIEWS.map(([key, label]) => (
        <Box key={`view-${key}`} flexShrink={0}>
          <Button
            key={`view-${key}`}
            label={label}
            onPress={views.press[key]}
            {...(isStyled ? { variant: key === views.current ? ('primary' as const) : ('secondary' as const) } : {})}
          />
        </Box>
      ))}
    </Box>
  )
  if (views !== null && views.body !== null) {
    return (
      <Box flexDirection="column">
        {viewButtons}
        {views.body}
      </Box>
    )
  }

  // The desktop's rules set the GitHub lists and the tasks apart. Without issues the lists' rule is above PRS.
  const hasIssues = sections.some(({ key }) => key === 'issues')
  const isRuled = (key: string) => key === 'issues' || key === 'tasks' || (key === 'pulls' && !hasIssues)

  return (
    <Box flexDirection="column">
      {viewButtons}
      {views === null && commandRow(buttons.map(key => [key, LABELS[key]] as const))}
      <Box flexDirection="row" flexWrap="wrap" justifyContent="space-between" columnGap={2} marginTop={1}>
        {/* It wraps: a long storage name must not cut the sync state that follows it. */}
        <Text wrap="wrap">{statusLine.text}</Text>
        {statusLine.checked !== null && <Text dimColor>{statusLine.checked}</Text>}
      </Box>
      <Box flexDirection="column" {...(isScrolling ? { overflowY: 'scroll' as const } : {})}>
        {sections.map(({ key, title, note, rows, button }) => (
          <Box key={key} flexDirection="column" marginTop={1}>
            {views !== null && isRuled(key) && <Text dimColor wrap="truncate-end">{'─'.repeat(views.width)}</Text>}
            <Box flexDirection="row" justifyContent="space-between" columnGap={1}>
              <Text bold>{title}</Text>
              {note !== null && <Text>{note}</Text>}
            </Box>
            {rows.map(row => {
              if (typeof row === 'string') return <Text wrap="truncate-end">{row}</Text>
              // The blank line is a margin on a box of its own, as in the first-time card.
              if ('text' in row) {
                return (
                  <Box marginTop={1}>
                    <Text wrap="truncate-end">{row.text}</Text>
                  </Box>
                )
              }
              // The label is already cut to the pane; the Text keeps a link to one line.
              return (
                <Text wrap="truncate-end">
                  <Link href={row.link.href}>{row.link.label}</Link>
                </Text>
              )
            })}
            {button !== null && buttonRow(button)}
          </Box>
        ))}
        {views !== null && views.bars.length > 0 && (
          <Box flexDirection="column" marginTop={1}>
            <Text dimColor wrap="truncate-end">{'─'.repeat(views.width)}</Text>
            {views.bars.map(({ label, percent, text, color }) => (
              <Progress key={label} label={label} value={percent} max={100} valueText={text} color={color} />
            ))}
          </Box>
        )}
        {views !== null && (
          <Box flexDirection="column" marginTop={1}>
            <Text dimColor wrap="truncate-end">{'─'.repeat(views.width)}</Text>
            {commandRow(DESKTOP_COMMANDS.filter(([key]) => buttons.includes(key)))}
          </Box>
        )}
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
