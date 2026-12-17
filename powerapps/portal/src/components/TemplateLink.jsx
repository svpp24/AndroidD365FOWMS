import { binsTemplate } from '../labels.js'

/** The bins template as a file. Made in the browser: a code app has no address of the middleware to download it from. */
export function TemplateLink({ children }) {
  return <a className="btn" href={`data:text/csv;charset=utf-8,${encodeURIComponent(binsTemplate)}`} download="bins-template.csv">{children}</a>
}
