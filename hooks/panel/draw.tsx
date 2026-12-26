// hooks/panel/draw.tsx — draws the sidebar pane from what logic.js says. It takes the surface's
// elements and what each button does from register.tsx, and touches no mod API.
import type { Elements, RenderNode } from 'claude-code'
import type { PanelNow } from '../../types'
import { headerRows } from './logic.js'

type CardTable = Pick<Elements['terminal'], 'Box' | 'Button' | 'Text'>
type Table = CardTable & Pick<Elements['terminal'], 'Link' | 'Progress'>
type Press = () => unknown

// From the build that draws the bars, a rule is a line as wide as the pane and what is under it stops
// short of its end, so it reads as nested. Before it, a rule is a run of characters: whether an older
// build takes a filled box is not known. `width` is that run's columns.
export function drawRule({ Box, Text }: Pick<CardTable, 'Box' | 'Text'>, isLined: boolean, width: number) {
  return isLined
    ? <Box width="100%" height={0.08} backgroundColor="promptBorder" marginBottom={1} />
    : <Text dimColor wrap="truncate-end">{'─'.repeat(width)}</Text>
}
export const insetOf = (isLined: boolean) => (isLined ? { paddingRight: 2 } : {})

/**
 * The view tabs at the top, and what the Memory, Search, Stats or Sync view draws in the place of the sections,
 * or null. `width` is the pane's columns, `isLined` is the desktop on 2.1.355 or later, which also
 * underlines the view tabs and puts Clear in the tasks' heading, and `bars` are
 * the usage bars over the commands.
 */
export type SidebarViews = {
  current: PanelNow['view']
  width: number
  isLined: boolean
  // `Search` and `Sync` need the build that draws the bars; `Search` is the desktop's alone.
  hasSearch: boolean
  hasSync: boolean
  // The desktop draws the commands without a frame.
  isPlain: boolean
  press: Record<PanelNow['view'], Press>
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
    // A link among the rows is drawn in its place, a row with `gapAbove` has a blank line above it, and
    // a row with `status` colours that word (`color` null draws it dim).
    rows: (string | { link: { label: string; href: string } } | { text: string; gapAbove: true }
      | { indent: string; status: string; color: string | null; rest: string })[]
    // Only the tasks' Clear: it empties the list it sits under.
    button: 'clear' | null
  }[]
}

const LABELS = { bar: 'Bar', compact: 'Compact', hide: 'Hide', review: 'Review', sync: 'Sync', clear: 'Clear' }
const VIEWS = [['overview', 'Overview'], ['now', 'Memory'], ['search', 'Search'], ['stats', 'Stats'], ['sync', 'Sync']] as const
// With views, the Overview says what each does, the actions before the two that change what is shown.
const VIEW_COMMANDS = [
  ['sync', 'Sync now'],
  ['compact', 'Compact hot tier'],
  ['review', 'Review sync items'],
  ['bar', 'Show as bar'],
  ['hide', 'Hide panel'],
] as const

// The plugin's public repository, where the footer's two links go.
const REPO_URL = 'https://github.com/strvmarv/total-recall'

// The header and the status line stay put; the sections scroll beneath them, where `isScrolling`
// says the build takes a box that scrolls. `views` is null where there is only this one view, and the
// commands are then in the header. With views the header is their tabs, and the commands follow the
// last section of the Overview. `footer` is the plugin's version, drawn last or null, and the pane's
// rows and columns: where the sections scroll, the version is pushed to the bottom of a pane they do not fill.
export function drawSidebar(
  { Box, Button, Link, Progress, Text }: Table,
  { statusLine, buttons, sections }: SidebarModel,
  press: { bar: Press; hide: Press; compact: Press; clear: Press; sync: Press; review: Press },
  isScrolling: boolean,
  views: SidebarViews | null = null,
  footer: { version: string | null; rows: number; columns: number } = { version: null, rows: 0, columns: 0 },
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
          <Button key={key} label={label} onPress={press[key]} {...(isStyled && views.isPlain ? { plain: true as const } : {})} />
        </Box>
      ))}
    </Box>
  )
  const isTab = (key: PanelNow['view']) =>
    (key !== 'search' || views?.hasSearch === true) && (key !== 'sync' || views?.hasSync === true)
  const viewButtons = views !== null && (
    <Box flexDirection="row" flexWrap="wrap" columnGap={views.isLined ? 3 : 1}>
      {/* Search needs a field and a choice, taken to be there from the same build as the bars. */}
      {VIEWS.filter(([key]) => isTab(key)).map(([key, label]) => (
        <Box key={`view-${key}`} flexShrink={0}>
          {views.isLined ? (
            // The button is the label and the line under it: `plain` takes the app's own frame off.
            <Button key={`view-${key}`} label={label} onPress={views.press[key]} plain>
              <Box flexDirection="column">
                <Text bold={key === views.current} dimColor={key !== views.current}>{label}</Text>
                <Box width="100%" height={0.15} backgroundColor={key === views.current ? 'claude' : 'promptBorder'} />
              </Box>
            </Button>
          ) : (
            <Button
              key={`view-${key}`}
              label={label}
              onPress={views.press[key]}
              {...(isStyled ? { variant: key === views.current ? ('primary' as const) : ('secondary' as const) } : {})}
            />
          )}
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

  // The desktop's rules set the GitHub lists, what is running and the tasks apart. Without issues the lists' rule is above PRS.
  const hasIssues = sections.some(({ key }) => key === 'issues')
  const isRuled = (key: string) => key === 'issues' || key === 'running' || key === 'tasks' || (key === 'pulls' && !hasIssues)

  const isLined = views?.isLined === true
  const inset = insetOf(isLined)
  // What is above the sections wraps with the pane's width and the status line's length.
  const headerLabels = views === null
    ? buttons.map(key => LABELS[key])
    : VIEWS.filter(([key]) => isTab(key)).map(([, label]) => label)
  const minRows = isScrolling && footer.version !== null
    ? Math.max(footer.rows - headerRows(footer.columns, headerLabels, statusLine), 0)
    : 0

  return (
    <Box flexDirection="column">
      {viewButtons}
      {views === null && commandRow(buttons.map(key => [key, LABELS[key]] as const))}
      <Box flexDirection="row" flexWrap="wrap" justifyContent="space-between" columnGap={2} marginTop={1} {...inset}>
        {/* It wraps: a long storage name must not cut the sync state that follows it. */}
        <Text wrap="wrap">{statusLine.text}</Text>
        {statusLine.checked !== null && <Text dimColor>{statusLine.checked}</Text>}
      </Box>
      <Box flexDirection="column" {...(isScrolling ? { overflowY: 'scroll' as const } : {})}>
        {/* The box that scrolls takes no minimum height, so the one inside it does. */}
        <Box flexDirection="column" {...(minRows > 0 ? { minHeight: minRows } : {})}>
          {sections.map(({ key, title, note, rows, button }) => (
            <Box key={key} flexDirection="column" marginTop={1}>
              {views !== null && isRuled(key) && drawRule({ Box, Text }, isLined, views.width)}
              <Box flexDirection="column" {...inset}>
                <Box flexDirection="row" justifyContent="space-between" columnGap={1}>
                  <Text bold>{title}</Text>
                  {button !== null && isLined ? (
                    <Box flexDirection="row" columnGap={2}>
                      {note !== null && <Text>{note}</Text>}
                      <Button key={button} label={LABELS[button]} onPress={press[button]} plain dimColor />
                    </Box>
                  ) : (
                    note !== null && <Text>{note}</Text>
                  )}
                </Box>
                {rows.map(row => {
                  if (typeof row === 'string') return <Text wrap="truncate-end">{row}</Text>
                  // Only the status is coloured; one with no colour of its own is dim.
                  if ('status' in row) {
                    return (
                      <Text wrap="truncate-end">
                        {row.indent}
                        <Text {...(row.color === null ? { dimColor: true } : { color: row.color })}>{row.status}</Text>
                        {row.rest}
                      </Text>
                    )
                  }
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
                {button !== null && !isLined && buttonRow(button)}
              </Box>
            </Box>
          ))}
          {views !== null && views.bars.length > 0 && (
            <Box flexDirection="column" marginTop={1}>
              {drawRule({ Box, Text }, isLined, views.width)}
              <Box flexDirection="column" {...inset}>
                {views.bars.map(({ label, percent, text, color }) => (
                  <Progress key={label} label={label} value={percent} max={100} valueText={text} color={color} />
                ))}
              </Box>
            </Box>
          )}
          {views !== null && (
            <Box flexDirection="column" marginTop={1}>
              {drawRule({ Box, Text }, isLined, views.width)}
              <Box flexDirection="column" {...inset}>{commandRow(VIEW_COMMANDS.filter(([key]) => buttons.includes(key)))}</Box>
            </Box>
          )}
          {footer.version !== null && <Box flexGrow={1} />}
          {footer.version !== null && (
            <Box flexDirection="row" justifyContent="flex-end" columnGap={1} marginTop={1} {...inset}>
              <Text dimColor>
                <Link href={REPO_URL}>total-recall</Link>
              </Text>
              <Text dimColor>
                <Link href={`${REPO_URL}/releases`}>{`v${footer.version}`}</Link>
              </Text>
            </Box>
          )}
        </Box>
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
