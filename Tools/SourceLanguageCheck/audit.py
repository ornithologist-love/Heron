import csv
import html
import json
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from collections import Counter, defaultdict
from functools import cache
from pathlib import Path

import tinycss2
from tree_sitter_language_pack import get_parser

LANG = {ext: lang for lang, exts in {
    'csharp':'cs csx', 'typescript':'ts mts cts', 'tsx':'tsx', 'javascript':'js jsx mjs cjs',
    'cpp':'c cc cpp h hpp', 'go':'go', 'python':'py', 'powershell':'ps1 psm1',
    'bash':'sh', 'xml':'xml axaml xaml csproj props targets', 'css':'css', 'scss':'scss',
    'yaml':'yaml yml', 'sql':'sql', 'vue':'vue', 'html':'html htm', 'rust':'rs'
}.items() for ext in exts.split()}
IGNORE = set('node_modules bin obj dist binaries intermediate saved vendor thirdparty'.split())
HAN = re.compile(r'[\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff\U00020000-\U000323af]')
FOREIGN = re.compile(r'[\u3040-\u30ff\uac00-\ud7af\u0400-\u052f\u0600-\u06ff]')
PARSER = cache(get_parser)
RULES = {'SL001':'Comment language', 'SL002':'Chinese literal', 'SL003':'Nonstandard accessor',
         'SL004':'UI or exception', 'SL005':'Diagnostic', 'SL006':'Unknown static key',
         'SL007':'Missing language', 'SL008':'Format arguments', 'SL009':'Duplicate key',
         'SL010':'Possibly unused', 'SL011':'Review comment meaning', 'SL012':'Inline localization',
         'INPUT':'Read or parse failure', 'DYNAMIC':'Resolve manually', 'DATA':'Test, prompt or locale data'}
BLOCK = {'SL001','SL006','SL007','SL008','SL009','INPUT'}
BLOCK.add('SL012')


def fields(value):
    indexes = []
    i = 0
    while i < len(value):
        if value.startswith(('{{','}}'),i):
            i += 2
        elif value[i] == '{':
            item = re.match(r'\{(\d+|[a-zA-Z_]\w*) *(?:, *-?\d+ *)?(?::[^{}]*)?\}',value[i:])
            if not item:
                raise ValueError('invalid format item')
            indexes.append(item[1])
            i += item.end()
        elif value[i] == '}':
            raise ValueError('unmatched closing brace')
        else:
            i += 1
    return sorted(indexes)


def catalog(text, report):
    def unique(pairs):
        result = {}
        for key,value in pairs:
            if key in result:
                report('SL009',key)
            result[key] = value
        return result
    data = json.loads(text,object_pairs_hook=unique)
    if not isinstance(data,dict) or not data:
        raise ValueError('expected a nonempty HeronText object')
    for key,row in data.items():
        if not key.strip() or not isinstance(row,dict) or any(not isinstance(row.get(lang),str) or not row[lang].strip() for lang in ('en','zh-Hans')):
            report('SL007',key)
            continue
        if HAN.search(row['en']) and not (row['en']==row['zh-Hans']=='简体中文' and key.endswith(('.zhHans','.zh'))):
            report('SL007',key+' (Han text in en)')
        try:
            if fields(row['en']) != fields(row['zh-Hans']):
                report('SL008',key)
        except ValueError as error:
            report('SL008',f'{key}: {error}')
    return data


def walk(node):
    stack = [node]
    while stack:
        current = stack.pop()
        yield current
        stack.extend(reversed(current.named_children))


def registered_web_tables(root, entry, entries):
    tree = PARSER('typescript').parse(entry.read_bytes().removeprefix(b'\xef\xbb\xbf'))
    if tree.root_node.has_error:
        return set()
    imports = {}
    for statement in tree.root_node.named_children:
        source = statement.child_by_field_name('source')
        if statement.type != 'import_statement' or not source:
            continue
        relative = source.text.decode()[1:-1]
        if not relative.startswith(('./','../')):
            continue
        target = (entry.parent/relative).resolve()
        if target not in entries or not target.is_relative_to(root):
            continue
        for spec in walk(statement):
            if spec.type == 'import_specifier':
                name = spec.child_by_field_name('name')
                alias = spec.child_by_field_name('alias') or name
                if name and alias:
                    imports[alias.text] = (target,name.text)

    registered = set()
    for node in walk(tree.root_node):
        if node.type != 'call_expression':
            continue
        function = node.child_by_field_name('function')
        args = node.child_by_field_name('arguments')
        if not function or function.text != b'ctx.locale.register' or not args:
            continue
        values = [arg for arg in args.named_children if arg.type != 'comment']
        if len(values) != 2 or values[0].type != 'string' or values[1].type != 'object':
            continue
        table = {}
        for member in values[1].named_children:
            if member.type == 'shorthand_property_identifier':
                table[member.text] = member.text
            elif member.type == 'pair':
                key, value = member.child_by_field_name('key'), member.child_by_field_name('value')
                if key and value and value.type == 'identifier':
                    table[key.text] = value.text
        zh = imports.get(table.get(b'zh'))
        en = imports.get(table.get(b'en'))
        if zh and en and zh[0] == en[0] and zh[1] != en[1]:
            registered.update((zh,en))
    return registered


def locale_objects(root, names):
    objects = set()
    for statement in root.named_children:
        if statement.type != 'export_statement':
            continue
        for node in walk(statement):
            if node.type != 'variable_declarator':
                continue
            name, value = node.child_by_field_name('name'), node.child_by_field_name('value')
            if name and name.text in names and value and value.type == 'object':
                objects.add(value.id)
    return objects


def tokens(text,lang,web,offset=0,locale_names=()):
    if lang == 'css':
        stack = list(tinycss2.parse_component_value_list(text))
        while stack:
            t = stack.pop()
            if t.type == 'error':
                yield 'INPUT',offset+t.source_line,t.message
            if t.type in ('comment','string'):
                yield t.type,offset+t.source_line,t.value
            stack.extend(getattr(t,'content',getattr(t,'arguments',[])))
        return
    tree = PARSER(lang).parse(text.encode())
    root = tree.root_node
    dictionaries = locale_objects(root,locale_names) if locale_names and not root.has_error else set()
    if root.has_error and (HAN.search(text) or lang=='csharp'):
        validators = {'typescript':['node',Path(__file__).with_name('validate.cjs'),web],
                      'rust':['rustfmt','+stable','--edition','2024','--emit','stdout']}
        if lang not in validators or subprocess.run(validators[lang],input=text.encode(),stdout=subprocess.DEVNULL).returncode:
            n = root
            while not n.is_error and not n.is_missing and any(c.has_error for c in n.children):
                n = next(c for c in n.children if c.has_error)
            yield 'INPUT',offset+n.start_point.row+1,'partial parse: '+lang
    stack = [(root,False)]
    while stack:
        n, in_dictionary = stack.pop()
        in_dictionary = in_dictionary or n.id in dictionaries
        kind = n.type.lower()
        line = offset+n.start_point.row+1
        if kind in ('comment','documentation_comment','doc_comment','line_comment','block_comment','multiline_comment','html_comment'):
            yield 'comment',line,n.text.decode().strip()
            continue
        if kind == 'raw_text' and lang in ('vue','html'):
            tag = n.parent.children[0].text.lower()
            sub = ('scss' if b'scss' in tag else 'css') if tag.startswith(b'<style') else ('typescript' if tag==b'{{' or b'ts' in tag else 'javascript')
            yield from tokens(n.text.decode(),sub,web,line-1)
            continue
        if lang=='csharp' and kind=='invocation_expression':
            name = n.child_by_field_name('function')
            args = n.child_by_field_name('arguments')
            if name and args:
                fn = name.text.decode()
                if re.fullmatch(r'(?:[\w.]+\.)?Tr|ControlText\.(?:Get|Format)',fn):
                    first = next((a for a in args.named_children if a.type=='argument'),None)
                    key = re.fullmatch(r'"([^"\\]+)"',first.text.decode()) if first else None
                    yield ('key' if key else 'DYNAMIC'),line,key[1] if key else n.text.decode()
                elif re.search(r'(?:PluginText\.(?:Get|Format)|\b\w+Text\.Labels\.Format)$',fn):
                    yield 'SL003',line,fn
                elif fn=='Pick' and HAN.search(args.text.decode()):
                    yield 'SL012',line,n.text.decode()
        if lang=='csharp' and kind=='element_access_expression':
            expression = n.child_by_field_name('expression')
            if expression and re.fullmatch(rb'(?:[\w.]+\.)?\w+Text\.Labels',expression.text):
                yield 'SL003',line,n.text.decode()
        if kind in ('string','string_literal','verbatim_string_literal','raw_string_literal','interpreted_string_literal',
                    'string_content','string_fragment','jsx_text','attribute_value','attvalue','chardata','text','string_value'):
            value = n.text.decode().strip()
            if HAN.search(value):
                yield ('DATA' if in_dictionary else 'string'),line,value
            stack.extend((c,False) for c in n.named_children if 'interpolation' in c.type or 'substitution' in c.type)
            continue
        stack.extend((c,in_dictionary and c.type in ('pair','object','string','template_string')) for c in reversed(n.named_children))


def files(repo):
    def git(*args):
        return subprocess.check_output(['git','-C',repo,*args]).decode('utf8')
    if Path(git('rev-parse','--show-toplevel').strip()).resolve()!=repo:
        raise ValueError(f'Not a checkout: {repo}')
    for path in sorted(set(git('ls-files','-z','--cached','--others','--exclude-standard').split('\0'))):
        if not path or IGNORE.intersection(path.lower().split('/')) or path.lower().endswith(('.g.cs','.generated.cs','.designer.cs','.min.js','.min.css')):
            continue
        file = repo/path
        if file.is_symlink() or not file.resolve().is_relative_to(repo):
            raise ValueError(f'Unsafe path: {path}')
        if file.is_file():
            yield file


def classify(path,source):
    if re.search(r'/(?:tests?|fixtures?|locales?|prompts?)(?:[./])|(?:\.test\.|tests\.cs$)', '/'+path.lower()):
        return 'DATA'
    if re.search(r'\b(?:Log\w*|logger|Console|Debug|Trace)\s*[.(]',source,re.I):
        return 'SL005'
    if re.search(r'\b(?:Text|Title|Header|Content|Watermark|ToolTip|Placeholder|Message)\s*=|throw new |\b(?:Show|Notify)\(',source):
        return 'SL004'
    return 'SL002'


def audit(repo,web,rows):
    paths = list(files(repo))
    projects = {p.parent:p for p in paths if p.suffix=='.csproj'}
    scopes = defaultdict(dict)
    uses = defaultdict(list)
    used = set()
    resources = set()
    samples = defaultdict(list)
    count = Counter(files=0,comments=0,resources=0,keys=0,references=0)

    def add(rule,p,line,detail):
        rows.append((repo.name,rule,p.relative_to(repo).as_posix(),line,detail[:280]))

    web_clients = repo/'Source/AI/packages/dsh-web/clients'
    client_files = {p for p in paths if p.is_relative_to(web_clients) and p.suffix=='.ts'}
    registered = defaultdict(set)
    for entry in sorted(p for p in client_files if p.name=='index.ts'):
        try:
            for target,name in registered_web_tables(web_clients,entry,client_files):
                registered[target].add(name)
        except (OSError,UnicodeError) as error:
            add('INPUT',entry,0,str(error))

    for proj in (p for p in paths if p.suffix=='.csproj'):
        folder = proj.parent
        try:
            for item in ET.parse(proj).iter('HeronText'):
                pattern = item.get('Include','').replace('\\','/')
                matches = [p for p in paths if p.parent==(folder/Path(pattern).parent).resolve() and p.match(Path(pattern).name)]
                if not matches:
                    add('INPUT',proj,0,'Unresolved HeronText: '+pattern)
                for p in matches:
                    if p not in resources:
                        count['resources'] += 1
                    def issue(rule,msg):
                        # This fixture exercises the documented single-language fallback.
                        if (p.relative_to(repo).as_posix(),rule,msg)==('Tests/Heron.ClientFramework.Tests/I18n/Sample.json','SL007','sample.partial'):
                            rule = 'DATA'
                        add(rule,p,0,msg)
                    data = catalog(p.read_text(encoding='utf-8-sig'),issue)
                    if p not in resources:
                        count['keys'] += len(data)
                    resources.add(p)
                    for key in data:
                        if key in scopes[folder]:
                            add('SL009',p,0,key+' in '+proj.name)
                        scopes[folder][key] = p
        except (OSError,ValueError,ET.ParseError) as error:
            add('INPUT',proj,0,str(error))

    for p in paths:
        lang = LANG.get(p.suffix.lower()[1:])
        path = p.relative_to(repo).as_posix()
        if not lang:
            if p.suffix=='.json' and p.parent.name=='I18n' and p not in resources and not path.startswith('Tests/'):
                add('SL003',p,0,'No HeronText declaration found')
            continue
        try:
            raw = p.read_bytes()
            text = raw.decode('utf-16' if raw.startswith((b'\xff\xfe',b'\xfe\xff')) else 'utf-8-sig')
            if re.search(r'^\s*(?://|/\*|<!--)\s*<auto-generated',text[:1024],re.M|re.I):
                continue
            count['files'] += 1
            folder = next((f for f in p.parents if f in projects),None)
            lines = text.split('\n')
            if lang=='xml':
                for match in re.finditer(r'\{\w+:Localized\s+([\w.-]+)',text):
                    uses[folder].append((p,text.count('\n',0,match.start())+1,match[1]))
            if lang!='csharp' and not (HAN.search(text) or FOREIGN.search(text)):
                continue
            for kind,line,value in tokens(text,lang,web,locale_names=registered.get(p,())):
                if kind=='comment':
                    count['comments'] += 1
                    if HAN.search(value) or FOREIGN.search(value):
                        add('SL001',p,line,value)
                    if '<summary>' in value and len(value)>42:
                        samples[value].append((p,line))
                elif kind=='key':
                    uses[folder].append((p,line,value))
                elif kind=='string':
                    if HAN.search(value):
                        add(classify(path,lines[line-1]),p,line,value)
                else:
                    add(kind,p,line,value)
        except (OSError,ValueError) as error:
            add('INPUT',p,0,str(error))
    for value,locations in samples.items():
        if len(locations)>=3:
            for p,line in locations:
                add('SL011',p,line,value)
    for folder,refs in uses.items():
        for p,line,key in refs:
            count['references'] += 1
            table = scopes.get(folder,{})
            variants = (key,key+'.win') if folder==repo/'HeronSourceControl/App' else (key,)
            for variant in variants:
                if variant in table:
                    used.add((table[variant],variant))
            if not any(k in table for k in variants):
                add('SL006' if table else 'DYNAMIC',p,line,key)
    for p,key in sorted({(p,k) for scope in scopes.values() for k,p in scope.items()}-used):
        add('SL010',p,0,key)
    return count


def run(heron,nest,out):
    heron,nest,out = (Path(p).resolve() for p in (heron,nest,out))
    if not (heron/'Source/ClientControls/Localization.targets').is_file() or not (nest/'HeronSnapshot/App').is_dir() or heron==nest:
        raise ValueError('Expected separate Heron and Nest roots')
    if not (nest/'BetterTaskManager/.git').exists():
        raise ValueError('Initialize the Nest BetterTaskManager submodule before running the audit')
    rows,summary = [],{}
    for repo in (heron,nest):
        stats = audit(repo,heron/'Source/AI',rows)
        if repo==nest and (nest/'BetterTaskManager/.git').exists():
            sub = nest/'BetterTaskManager'
            if sub.resolve().parent!=nest:
                raise ValueError('Unexpected submodule path')
            extra = []
            stats.update(audit(sub,heron/'Source/AI',extra))
            rows.extend((repo.name,rule,'BetterTaskManager/'+p,line,detail) for _,rule,p,line,detail in extra)
        stats.update(r[1] for r in rows if r[0]==repo.name)
        summary[repo.name] = dict(stats)
        print(repo.name,dict(stats),flush=True)
    out.mkdir(parents=True,exist_ok=True)
    rows.sort(key=lambda x:(x[1],x[0],x[2],x[3],x[4]))
    for name,data in [('summary',summary),('findings',rows)]:
        (out/(name+'.json')).write_text(json.dumps(data,ensure_ascii=False,indent=2),encoding='utf8')
    with (out/'findings.csv').open('w',encoding='utf-8-sig',newline='') as f:
        writer = csv.writer(f)
        writer.writerow(['Repository','Rule','Path','Line','Detail'])
        for row in rows:
            writer.writerow(["'"+v if isinstance(v,str) and v.lstrip().startswith(('=','+','-','@')) else v for v in row])
    with (out/'index.html').open('w',encoding='utf8') as f:
        f.write('<!doctype html><meta charset=utf-8><title>Source language audit</title><style>body{font:15px system-ui;margin:4%}td{padding:6px;border-bottom:1px solid #ddd;overflow-wrap:anywhere}summary{padding:10px;color:#056;cursor:pointer}.fail{color:#b22}</style><h1>Heron / Nest · Source language audit</h1><a href="findings.csv">CSV</a> · <a href="findings.json">JSON</a>')
        for repo,stats in summary.items():
            f.write(f'<h2>{html.escape(repo)}</h2><p>{stats["files"]} files · {stats["keys"]} keys · {stats["references"]} static references</p>')
        for rule,title in RULES.items():
            hits = [r for r in rows if r[1]==rule]
            severity = 'fail' if hits and rule in BLOCK else 'review'
            f.write(f'<details><summary class="{severity}">{rule} · {title} ({len(hits)})</summary><table>')
            for repo,_,path,line,detail in hits:
                f.write(f'<tr><td>{html.escape(repo+"/"+path)}:{line}</td><td>{html.escape(detail)}</td></tr>')
            f.write('</table></details>')
    return int(any(row[1] in BLOCK for row in rows))


if __name__=='__main__':
    sys.exit(run(*sys.argv[1:]))
