// hooks/panel/review-draw.tsx — draws the review rows of the Sync view from what review-logic.js says.
// As sync-draw.tsx, it takes the surface's elements and what each press does, and touches no mod API.
import type { Elements } from 'claude-code'
import { drawRule, insetOf } from './draw'

// @ts-ignore: plain JavaScript without declarations, tested by logic.test.js
import { cutToWidth } from './logic.js'

type Table = Pick<Elements['terminal'], 'Box' | 'Button' | 'Text'>

export type ReviewModel = {
  notice: string | null
  sections: {
    key: 'waiting' | 'held'
    title: string
    rows: {
      key: string
      label: string
      preview: string | null
      isOpen: boolean
      detail: { lines: string[]; buttons: { key: string; label: string }[]; warning: string | null } | null
    }[]
    // `<first>-<last> of <n>`, when there is more than a page.
    range: string | null
    hasBack: boolean
    hasMore: boolean
  }[]
}

export type ReviewPress = {
  row(key: string): unknown
  page(section: 'waiting' | 'held', step: number): unknown
  answer(key: string, action: string): unknown
}

// Null where there is nothing to draw. `isStyled` is as in drawRow of now-draw.tsx.
export function drawReview(
  { Box, Button, Text }: Table,
  { notice, sections }: ReviewModel,
  press: ReviewPress,
  { isStyled, isLined, width, labelWidth }: { isStyled: boolean; isLined: boolean; width: number; labelWidth: number },
) {
  if (notice === null && sections.length === 0) return null
  // A box of its own keeps a button to its label's width.
  const button = (key: string, label: string, onPress: () => unknown) => (
    <Box key={key} flexShrink={0}>
      <Button key={key} label={label} onPress={onPress} />
    </Box>
  )

  return (
    <Box flexDirection="column">
      {notice !== null && (
        <Box marginTop={1} {...insetOf(isLined)}>
          <Text dimColor wrap="wrap">{notice}</Text>
        </Box>
      )}
      {sections.map(({ key: section, title, rows, range, hasBack, hasMore }) => (
        <Box key={`review-${section}`} flexDirection="column" marginTop={1}>
          {drawRule({ Box, Text }, isLined, width)}
          <Box flexDirection="column" {...insetOf(isLined)}>
            <Text bold>{title}</Text>
            {rows.map(({ key, label, preview, detail }) => (
              <Box key={`review:${key}`} flexDirection="column">
                <Box flexDirection="row">
                  <Button
                    key={`review:${key}`}
                    label={cutToWidth(`› ${label}${preview === null ? '' : ` · ${preview}`}`, labelWidth)}
                    onPress={() => press.row(key)}
                    {...(isStyled ? { plain: true as const } : {})}
                  />
                </Box>
                {detail !== null && (
                  <Box flexDirection="column">
                    {detail.lines.map(line => <Text wrap="wrap">{line}</Text>)}
                    {detail.warning !== null && <Text wrap="wrap">{detail.warning}</Text>}
                    {detail.buttons.length > 0 && (
                      <Box flexDirection="row" flexWrap="wrap" columnGap={1}>
                        {detail.buttons.map(one =>
                          button(`answer-${one.key}`, one.label, () => press.answer(key, one.key)))}
                      </Box>
                    )}
                  </Box>
                )}
              </Box>
            ))}
            {range !== null && (
              <Box flexDirection="row" columnGap={1}>
                <Text dimColor>{range}</Text>
                {hasBack && button(`review-back-${section}`, 'Back', () => press.page(section, -1))}
                {hasMore && button(`review-more-${section}`, 'More', () => press.page(section, 1))}
              </Box>
            )}
          </Box>
        </Box>
      ))}
    </Box>
  )
}
