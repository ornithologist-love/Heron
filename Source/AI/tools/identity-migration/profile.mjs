// The YAML entry dialect from vendor/include preserves expressions as data.
import * as yaml from 'js-yaml'

const JsExpr = new yaml.Type('tag:yaml.org,2002:js', {
  kind: 'scalar',
  resolve: data => typeof data === 'string',
  construct: data => ({ __jsExpr: data }),
  predicate: value => value instanceof Object && '__jsExpr' in value,
  represent: data => data.__jsExpr,
})

export const entryListSchema = yaml.JSON_SCHEMA.extend(JsExpr)
