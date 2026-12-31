import unittest
from pathlib import Path
from tempfile import TemporaryDirectory

from audit import catalog, fields, registered_web_tables, tokens


class AuditTests(unittest.TestCase):
    def parse(self,code,lang='csharp'):
        return list(tokens(code,lang,None))

    def test_doc_and_literal(self):
        hits = self.parse('/// 中文\nclass Foo { string s = "// 中文"; /* 中文 */ }')
        self.assertEqual([t[0] for t in hits],['comment','string','comment'])

    def test_rust(self):
        self.assertEqual(self.parse('//! 中文\nfn main() {}','rust')[0][0],'comment')

    def test_static_and_dynamic(self):
        hits = self.parse('class Foo { void M(){ Tr("item", 1); Tr(key); } }')
        self.assertEqual(hits,[('key',1,'item'),('DYNAMIC',1,'Tr(key)')])

    def test_format(self):
        self.assertEqual(fields('{{0}} {1:N1} {0,-10}'),['0','1'])
        self.assertEqual(fields('{language}'),['language'])
        with self.assertRaises(ValueError):
            fields('{0')

    def test_catalog(self):
        errors = []
        catalog('{"k":{},"k":{"en":"x {0}","zh-Hans":"值 {1}"},"missing":{}}',lambda code,key:errors.append(code))
        self.assertEqual(errors,['SL009','SL008','SL007'])

    def test_inline(self):
        hits = self.parse('class Foo { string M() => Pick("值", "Value"); }')
        self.assertIn('SL012',[h[0] for h in hits])

    def test_nonstandard_catalog_access(self):
        hits = self.parse('class Foo { void M() { var x = FleetText.Labels["fleet.add"]; var y = FleetText.Labels.Format("fleet.expand", 2); Tr("fleet.add"); } }')
        self.assertEqual([t[0] for t in hits],['SL003','SL003','key'])

    def test_registered_web_tables(self):
        with TemporaryDirectory() as temp:
            root = Path(temp).resolve()
            entry, target = root/'index.ts', root/'labels.ts'
            entry.write_text("import { zh as localZh, en as localEn } from './labels.ts';\n"
                             "ctx.effect(() => ctx.locale.register('space', { zh: localZh, en: localEn }));",
                             encoding='utf8')
            registered = registered_web_tables(root,entry,{entry,target})
            self.assertEqual(registered,{(target,b'zh'),(target,b'en')})
            self.assertEqual(registered_web_tables(root,entry,{entry}),set())
            code = "export const zh = { nested: { label: '工作区' }, /* 中文 */ action: make('中文') };\nconst label = '硬编码';"
            hits = list(tokens(code,'typescript',None,locale_names={name for _,name in registered}))
            self.assertEqual([t[0] for t in hits],['DATA','comment','string','string'])
            self.assertEqual([t[0] for t in self.parse(code,'typescript')],['string','comment','string','string'])
