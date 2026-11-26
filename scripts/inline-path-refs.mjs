/**
 * Reads an OpenAPI spec that may use path-item $ref to external files and
 * returns a fully inlined plain object (path items resolved, component $refs
 * rewritten to root-relative `#/...` pointers).
 *
 * @param {string} specPath  Absolute path to the root spec file.
 * @returns {object}  Plain JS object representing the fully inlined spec.
 */
import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import YAML from 'yaml';

export function inlinePathRefs(specPath) {
  const rootDir = dirname(specPath);
  const doc = YAML.parse(readFileSync(specPath, 'utf8'));

  if (!doc.paths) return doc;

  for (const [path, pathItem] of Object.entries(doc.paths)) {
    if (!pathItem || !pathItem.$ref) continue;

    const [filePart, fragment] = pathItem.$ref.split('#');
    const absFile = resolve(rootDir, filePart);
    const fileDoc = YAML.parse(readFileSync(absFile, 'utf8'));

    // Navigate to the fragment (e.g. /collection or /item)
    let resolved = fileDoc;
    if (fragment) {
      for (const key of fragment.split('/').filter(Boolean)) {
        resolved = resolved[key];
      }
    }

    // Rewrite back-refs: '../odata-api.yaml#/' → '#/'
    // (works for any relative path ending in the root spec filename)
    const rootName = specPath.split(/[\\/]/).pop();
    const rewriteRefs = (node) => {
      if (!node || typeof node !== 'object') return node;
      if (Array.isArray(node)) return node.map(rewriteRefs);
      const out = {};
      for (const [k, v] of Object.entries(node)) {
        if (k === '$ref' && typeof v === 'string') {
          // e.g. '../odata-api.yaml#/components/schemas/Foo'
          const match = v.match(new RegExp(`${escapeRegex(rootName)}#(.*)`));
          out[k] = match ? `#${match[1]}` : v;
        } else {
          out[k] = rewriteRefs(v);
        }
      }
      return out;
    };

    doc.paths[path] = rewriteRefs(resolved);
  }

  return doc;
}

function escapeRegex(str) {
  return str.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}
