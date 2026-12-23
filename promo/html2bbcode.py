#!/usr/bin/env python3
"""Turn the GameBanana (HTML) mod description into Nexus Mods BBCode.

usage: html2bbcode.py description.html   ->   description.bbcode.txt
"""
import html
import re
import sys


def convert(s):
    s = re.sub(r'\r?\n', '\n', s)
    s = re.sub(r'\n\s*(?=<)', '', s)                       # line breaks between tags are not text
    s = re.sub(r'<br\s*/?>', '\n', s)
    s = re.sub(r'<img [^>]*src="([^"]*)"[^>]*>', r'[img]\1[/img]\n', s)
    s = re.sub(r'<a [^>]*href="([^"]*)"[^>]*>(.*?)</a>', r'[url=\1]\2[/url]', s)
    s = re.sub(r'<h[1-6][^>]*>(.*?)</h[1-6]>', r'\n[size=5][b]\1[/b][/size]\n', s)
    s = re.sub(r'<(/?)(?:strong|b)>', r'[\1b]', s)
    s = re.sub(r'<(/?)(?:em|i)>', r'[\1i]', s)
    s = re.sub(r'<ol[^>]*>|<ul[^>]*content_list_ordered[^>]*>', '\n[list=1]', s)
    # a </ul> closes whichever kind of list is open
    out, stack = [], []
    for part in re.split(r'(\[list=1\]|<ul[^>]*>|</ul>|</ol>)', s):
        if part == '[list=1]':
            stack.append('[/list]')
        elif part.startswith('<ul'):
            stack.append('[/list]')
            part = '\n[list]'
        elif part in ('</ul>', '</ol>'):
            part = '\n' + stack.pop() + '\n'
        out.append(part)
    s = ''.join(out)
    s = re.sub(r'<li[^>]*>', '\n[*]', s)
    s = s.replace('</li>', '')
    s = html.unescape(s).replace('\xa0', ' ')
    return re.sub(r'\n{3,}', '\n\n', s).strip() + '\n'


if __name__ == '__main__':
    src = sys.argv[1]
    dst = re.sub(r'\.html?$', '', src) + '.bbcode.txt'
    text = convert(open(src, encoding='utf-8').read())
    open(dst, 'w', encoding='utf-8').write(text)
    left = sorted(set(re.findall(r'</?[a-zA-Z][^>]{0,30}>', text)))
    print(dst, len(text), 'characters; HTML tags left:', left or 'none',
          '| lists', text.count('[list'), '/', text.count('[/list]'))
