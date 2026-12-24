import { expect, it } from 'vitest'
import { decodePolyline } from './polyline'

it('decodes the example from Google’s polyline docs', () => {
  expect(decodePolyline('_p~iF~ps|U_ulLnnqC_mqNvxq`@')).toEqual([
    [38.5, -120.2],
    [40.7, -120.95],
    [43.252, -126.453],
  ])
})

it('decodes nothing from an empty polyline', () => {
  expect(decodePolyline('')).toEqual([])
})

it('decodes negative and zero steps (a shape doubling back on itself)', () => {
  // Near Park Street, then 0.001° north and east, then back to where it started.
  expect(decodePolyline('ivoaGbnvpLgEgEfEfE')).toEqual([[42.35637, -71.0629], [42.35737, -71.0619], [42.35637, -71.0629]])
})

// Regression: a cut-off answer left half a point, and the missing longitude decoded as 0, drawing a line from Boston
// to the Gulf of Guinea across the map.
it.each([
  ['after a latitude', '_p~iF~ps|U_ulL'],
  ['inside a latitude', '_p~iF~ps|U_u'],
  ['inside a longitude', '_p~iF~ps|U_ulLnn'],
])('drops a point cut off %s, keeping the whole points before it', (_, encoded) => {
  expect(decodePolyline(encoded)).toEqual([[38.5, -120.2]])
})
