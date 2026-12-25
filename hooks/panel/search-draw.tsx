// hooks/panel/search-draw.tsx — draws the Search view from what search-logic.js says. As now-draw.tsx,
// it takes the surface's elements and what each press does, and touches no mod API.
import type { Elements } from 'claude-code'
import type { ListKey, SearchKind } from '../../types'
import { insetOf } from './draw'
import { drawRow } from './now-draw'
import type { NowModel, RowButton } from './now-draw'

type Table = Pick<Elements['desktop'], 'Box' | 'Button' | 'Input' | 'Select' | 'Text'>

export type SearchModel = {
  // Not so under a store the panel cannot search: then there is the notice alone.
  isAvailable: boolean
  kinds: { value: SearchKind; label: string }[]
  kind: SearchKind
  query: string
  // Said above the rows, or in their place.
  notice: string | null
  rows: {
    key: string
    id: string
    label: string
    note: string | null
    open: NowModel['lists'][number]['rows'][number]['open']
  }[]
}

export type SearchPress = {
  search(query: string): unknown
  kind(kind: SearchKind): unknown
  row(list: ListKey, id: string): unknown
  act(name: RowButton, id: string): unknown
}

// The styles are as drawNow's.
export function drawSearch(
  { Box, Button, Input, Select, Text }: Table,
  { isAvailable, kinds, kind, query, notice, rows }: SearchModel,
  press: SearchPress,
  { isScrolling, isStyled, isLined }: { isScrolling: boolean; isStyled: boolean; isLined: boolean },
) {
  return (
    <Box flexDirection="column" {...(isScrolling ? { overflowY: 'scroll' as const } : {})}>
      <Box flexDirection="column" marginTop={1} {...insetOf(isLined)}>
        {isAvailable && (
          <Select key="search-kind" options={kinds} value={kind} onSelect={value => press.kind(value as SearchKind)} />
        )}
        {isAvailable && <Input key="search-query" value={query} submitLabel="search" onSubmit={press.search} />}
        {notice !== null && <Text dimColor wrap="wrap">{notice}</Text>}
        {rows.map(row => drawRow({ Box, Button, Text }, row, row.note, {
          row: () => press.row('results', row.id), act: name => press.act(name, row.id),
        }, isStyled))}
      </Box>
    </Box>
  )
}
