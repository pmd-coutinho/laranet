#!/usr/bin/env python3
"""M18 conformance: writes cases.json, the inputs laravel.php renders with Laravel and MailConformanceM18Tests with LaraNet."""
import json, os

here = os.path.dirname(os.path.abspath(__file__))

markdown = {
    "paragraph": "Hello world.",
    "two-paragraphs": "First line\nsame paragraph.\n\nSecond paragraph.",
    "headings": "# One\n## Two\n### Three\n#### Four\n##### Five\n###### Six",
    "setext": "Title\n=====\n\nSub\n---",
    "emphasis": "*em* _em_ **strong** __strong__ ***both*** a*b*c",
    "links": "[Laravel](https://laravel.com) and [titled](https://example.com \"The title\") and <https://auto.example.com> and <mail@example.com>",
    "unsafe-links": "[js](javascript:alert(1)) [vb](vbscript:x) [file](file:///etc/passwd) [data](data:text/html,x) [img](data:image/png;base64,AAAA)",
    "images": "![Alt text](https://example.com/a.png \"T\") ![unsafe](javascript:x)",
    "reference-links": "[foo][bar]\n\n[bar]: https://example.com/ref \"Ref\"",
    "lists": "- one\n- two\n  - nested\n- three\n\n1. first\n2. second\n\n3) third",
    "loose-list": "- a\n\n- b\n\n  continued\n",
    "blockquote": "> quoted\n> > nested\n\nafter",
    "code": "Use `code` here.\n\n```php\n<?php echo \"hi\"; ?>\n```\n\n    indented <b>code</b>\n",
    "html-block": "<table class=\"x\">\n<tr>\n<td>cell</td>\n</tr>\n</table>\n\nAfter *table*.",
    "html-block-indented": "<div>\n    <p>kept</p>\n</div>\n\n    code now",
    "html-inline": "Text with <span class=\"a\">span</span> and <br> break.",
    "html-comment": "<!-- comment -->\n\nText",
    "hard-breaks": "line one  \nline two\\\nline three<br>\nline four",
    "entities": "&copy; &amp; &#039; &#39; &quot; &nbsp; &bogus; AT&T 5 < 6 > 4 \"q\" 'a'",
    "escapes": "\\*not em\\* \\[not link\\] \\# \\\\ \\` \\_",
    "table": "| Name | Qty | Price |\n|:-----|:---:|------:|\n| Apple | 1 | $1.00 |\n| *Pear* | 20 | `$2` |",
    "table-escaped-pipe": "| a | b |\n|---|---|\n| x \\| y | z |\n| only |",
    "table-no-body": "| h1 | h2 |\n| -- | -- |",
    "thematic": "a\n\n***\n\nb\n\n- - -",
    "unicode": "Olá — ação ✓ 日本 😀 «quote»",
    "strikethrough-off": "~~not struck~~",
    "empty": "",
    "whitespace-only": "   \n  \n",
    "trailing-newlines": "text\n\n\n",
    "tabs": "\tcode with tab\n\n-\tlist with tab",
    "mail-button-like": "Intro line.\n\n<table class=\"action\" align=\"center\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" role=\"presentation\">\n<tr>\n<td align=\"center\">\n<a href=\"https://example.com/a?b=1&c=2\" class=\"button button-primary\" target=\"_blank\" rel=\"noopener\">Go</a>\n</td>\n</tr>\n</table>\nOutro after table without blank line.\n\nRegards,<br>\nApp",
    "autolink-not-extension": "www.example.com and https://bare.example.com stay text",
    "link-with-ampersand": "[a](https://example.com/?a=1&b=2) [b](<https://example.com/with space>) [c](https://example.com/q?x=\"y\")",
    "nested-emphasis-link": "**[bold link](https://example.com)** and *[em](/relative)*",
    "numbered-start": "7. seven\n8. eight",
    "heading-trailing-hashes": "# Title #\n## Two ##   ",
    "setext-paragraph-continuation": "a\nb\n===",
    "html-entities-in-code": "`<tag> & \"q\"`",
    "lazy-blockquote": "> a\nb",
    "backslash-newline-end": "end\\",
    "list-interrupt-paragraph": "para\n- item\n\npara\n2. not a list",
    # M18 review N1: GFM splits a row on a pipe inside a code span; an image's alt keeps inline HTML as text.
    "table-pipe-in-code": "| a | b |\n|:-|-:|\n| 1 |\n| 1 | 2 | 3 |\n| `|` | \\| |\n",
    "image-alt-html": "![x](javascript:alert(1)) ![y](data:image/png;base64,AA) ![z <b>](a.png \"t&\") ![*em* `c` &amp; x](b.png)",
}

inline_css = "body { color: red; } p { margin: 0; } .a { font-weight: bold; } #id { color: blue; } p.a { color: green; } div p { padding: 1px; } div > p { padding: 2px; } a { color: #18181b; } a:hover { color: red; } p::first-line { x: y; } .b, .c { border: 1px solid red; } [title] { title: yes; } [data-x=\"1\"] { data: one; } li:first-child { first: yes; } li:last-child { last: yes; } span:not(.a) { not-a: yes; } .imp { color: red !important; } .imp2 { color: blue; } p:last-of-type { last-type: yes; } td:empty { empty: yes; } li:nth-child(2) { nth: two; }"

inline = [
    ("simple", "<html><body><p>Hi</p></body></html>", "p { color: red; }"),
    ("no-html-element", "<p>Hi</p><div>there</div>", "p { color: red; }"),
    ("html5-doctype", "<!DOCTYPE html>\n<html>\n<head>\n<title>T</title>\n</head>\n<body>\n<p class=\"a\">x</p>\n</body>\n</html>\n", inline_css),
    ("xhtml-doctype", "<!DOCTYPE html PUBLIC \"-//W3C//DTD XHTML 1.0 Transitional//EN\" \"http://www.w3.org/TR/xhtml1/DTD/xhtml1-transitional.dtd\">\n<html xmlns=\"http://www.w3.org/1999/xhtml\" lang=\"en\">\n<head>\n<title>T</title>\n<meta name=\"viewport\" content=\"width=device-width, initial-scale=1.0\" />\n<meta http-equiv=\"Content-Type\" content=\"text/html; charset=UTF-8\" />\n<style>\n@media only screen and (max-width: 600px) {\n.inner-body {\nwidth: 100% !important;\n}\n}\n</style>\n</head>\n<body>\n\n<table class=\"wrapper\" width=\"100%\">\n<tr>\n<td align=\"center\">\n<p class=\"a b\" id=\"id\">x <span>s</span> <span class=\"a\">t</span></p>\n</td>\n</tr>\n</table>\n</body>\n</html>\n", inline_css),
    ("existing-style", "<html><body><p style=\"color: black; margin:5px\">x</p><p style=\"\">y</p><p style=\"color:pink;\">z</p></body></html>", "p { color: red; padding: 0; } p { margin: 1px; }"),
    ("important", "<html><body><p class=\"imp imp2\">x</p><p class=\"imp2 imp\" style=\"color: green\">y</p></body></html>", inline_css),
    ("specificity-order", "<html><body><div><p class=\"a\" id=\"id\">x</p><p>y</p></div></body></html>", inline_css),
    ("lists", "<html><body><ul><li>1</li><li>2</li><li>3</li></ul><ol>\n<li>a</li>\n<li>b</li>\n</ol></body></html>", inline_css),
    ("attributes", "<html><body><p title=\"t\" data-x=\"1\">x</p><p data-x=\"2\">y</p><td></td></body></html>", inline_css),
    ("void-elements", "<html><head><meta charset=\"utf-8\"><link rel=\"stylesheet\" href=\"x.css\"></head><body><p>a<br>b<br/>c</p><img src=\"a.png\" alt=\"A\"><hr><input type=\"checkbox\" checked disabled></body></html>", "img { max-width: 100%; } br { x: y; } hr { border: 0; }"),
    ("implied-end-tags", "<html><body><p>one<p>two<div>three</div><ul><li>a<li>b</ul></body></html>", "p { color: red; }"),
    ("entities-and-unicode", "<html><body><p>&copy; &amp; &lt;b&gt; &nbsp; &quot;q&quot; &#039;a&#039; Olá ✓ 😀 日本</p><a href=\"https://example.com/?a=1&amp;b=2\" title=\"a &amp; b &quot;c&quot; Olá\">l</a></body></html>", "a { color: red; }"),
    ("href-escaping", "<html><body><a href=\"https://example.com/a b?c=d e&amp;f=ç#frag ment\">x</a><a href=\"mailto:a@b.com\">m</a><img src=\"https://x.test/ü.png\"><a name=\"n a\">n</a></body></html>", "a { color: red; }"),
    ("comments", "<html><body><!-- Email Body --><p>x</p>\n<!-- another -->\n</body></html>", "p { color: red; }"),
    ("whitespace", "<html>\n<head>\n<title>T</title>\n</head>\n<body>\n\n<p>\n  spaced   text\n</p>\n\n<div>\n<span>a</span> <span>b</span>\n</div>\n</body>\n</html>", "span { color: red; }"),
    ("inline-formatting", "<html><body><table><tr><td><a href=\"x\"><b>bold</b></a> <em>em</em> <strong>s</strong> <code>c</code></td></tr></table><p>text<span>x</span><a>y</a></p><div><div><p>deep</p></div></div></body></html>", "td { padding: 0; }"),
    ("pre-textarea", "<html><body><pre>\n  line1\n  line2\n</pre><textarea>\n t </textarea><pre><code>x\ny</code></pre></body></html>", "pre { color: red; }"),
    ("script-style-body", "<html><head><style>p { color: blue; }</style></head><body><p>x</p><script>var a = '<p>';</script></body></html>", "p { margin: 0; }"),
    ("style-tag-rules", "<html><head><style type=\"text/css\">\n/* comment */ p { color: blue; } .x { y: z; }\n</style><style>div { a: b; }</style></head><body><p class=\"x\">x</p><div>d</div></body></html>", None),
    ("empty-css", "<html><body><p>x</p></body></html>", ""),
    ("css-comments-charset", "<html><body><p class=\"a\">x</p></body></html>", "@charset \"UTF-8\";\n/* c */ p { color: red; /* inner */ background: url(\"x.png\"); }\n.a{font-family:\"Segoe UI\", Arial}\n@media print { p { color: black; } }\n@font-face { font-family: x; src: url(x.woff); }"),
    ("base64", "<html><body><p>x</p></body></html>", "p { background: url(data:image/png;base64,iVBORw0KGgo=); color: red; }"),
    ("not-selectors", "<html><body><p>a</p><span>b</span><span class=\"a\">c</span><br><code>d</code><table><tr><td>e</td></tr></table></body></html>", "body, body *:not(html):not(style):not(br):not(tr):not(code) { box-sizing: border-box; }"),
    ("panel-last-of-type", "<html><body><table><tr><td class=\"panel-item\"><p>one</p><p>two</p><div>x</div></td></tr></table></body></html>", ".panel-item p:last-of-type { margin-bottom: 0; } .panel-item { padding: 0; }"),
    ("siblings", "<html><body><h1>t</h1><p>a</p><p>b</p><h2>u</h2><p>c</p></body></html>", "h1 + p { first: yes; } h1 ~ p { after: yes; } h2 + p { h2: yes; }"),
    ("case-insensitive-tags", "<HTML><BODY><P CLASS=\"A\">x</P><Div>y</Div></BODY></HTML>", "p { color: red; } div { a: b; } .A { c: d; }"),
    ("uppercase-selector", "<html><body><p>x</p></body></html>", "P { color: red; }"),
    ("invalid-selector", "<html><body><p>x</p></body></html>", "p:hover { a: b; } p[ { c: d; } p { e: f; } ::selection { g: h; } :not(p) { i: j; }"),
    ("nbsp-and-tabs", "<html><body><p>a&nbsp;b\tc</p></body></html>", "p { color: red; }"),
    ("empty-elements", "<html><body><p></p><div></div><span></span><td></td><a href=\"x\"></a></body></html>", "p { a: b; }"),
    ("body-text-direct", "<html><body>text directly<p>p</p>tail</body></html>", "p { a: b; }"),
    ("head-only", "<html><head><title>x</title></head></html>", "title { a: b; }"),
    ("only-text", "plain text", "p { a: b; }"),
    ("table-structure", "<html><body><table class=\"t\">\n<thead>\n<tr>\n<th align=\"left\">A</th>\n<th align=\"center\">B</th>\n</tr>\n</thead>\n<tbody>\n<tr>\n<td align=\"left\">1</td>\n<td align=\"center\">2</td>\n</tr>\n</tbody>\n</table></body></html>", ".t th { a: b; } .t td { c: d; }"),
    ("boolean-attributes", "<html><body><input type=\"checkbox\" checked=\"checked\"><option selected>x</option><td nowrap>y</td></body></html>", "input { a: b; }"),
    ("attribute-quotes", "<html><body><p title='single \"double\"' data-a=\"it's\">x</p></body></html>", "p { font-family: \"Segoe UI\"; }"),
]

notifications = [
    ("basic", "en", [["greeting", ["Hello Ana!"]], ["line", ["Your post was published."]], ["action", ["View post", "https://example.com/posts/1"]], ["line", ["Thank you for writing."]]]),
    ("defaults", "en", [["line", ["Only a line."]]]),
    ("error", "en", [["error", []], ["subject", ["Failed"]], ["line", ["Something failed."]], ["action", ["Retry", "https://example.com/retry"]]]),
    ("success", "en", [["success", []], ["line", ["It worked."]], ["action", ["See", "https://example.com/see?a=1&b=2"]], ["salutation", ["Bye, team"]]]),
    ("no-action", "en", [["greeting", ["Hi"]], ["line", ["Intro one."]], ["line", ["Intro two with *markdown* and <b>html</b>."]], ["salutation", ["Thanks"]]]),
    ("mailto-action", "en", [["line", ["Contact us."]], ["action", ["Email us", "mailto:help@example.com"]]]),
    ("special-chars", "en", [["greeting", ["Olá & <Ana> \"quoted\" it's"]], ["line", ["Price: 5 < 6 & 7 > 3 — ação ✓"]], ["action", ["Go & see \"it\"", "https://example.com/?q=a&r=<b>"]], ["line", ["[not a link] *em* `code`"]]]),
    ("multiline-line", "en", [["line", ["first\n   second\r\nthird  "]], ["lines", [["a", "b"]]]]),
    ("localized", "pt", [["line", ["Linha."]], ["action", ["Ver", "https://example.com/ver"]]]),
    ("localized-error", "pt", [["error", []], ["line", ["Falhou."]]]),
]

strip_tags = {
    "basic": "<p>Hello <b>world</b></p>",
    "comments": "a<!-- c -->b<?php x ?>c",
    "attributes-with-gt": "<a href=\"x>y\">link</a> after",
    "unclosed": "text <b unclosed",
    "lt-not-tag": "5 < 6 and 7 > 3",
    "entities": "&amp; &lt;b&gt; stays",
    "table": "<tr>\n<td class=\"header\">\n<a href=\"http://x\">\nApp\n</a>\n</td>\n</tr>",
    "quotes-in-text": "it's \"quoted\" <i>x</i>",
    "doctype": "<!DOCTYPE html><html>x</html>",
}

mailables = [
    {"id": "order-shipped", "view": "mail.order-shipped", "data": {"orderId": 1042, "customer": "Ana & Bob", "url": "https://shop.example.com/orders/1042", "items": [{"name": "Book <one>", "qty": 1, "price": "$10.00"}, {"name": "Pen", "qty": 3, "price": "$3.00"}], "note": "Thanks for *shopping*!"}},
    {"id": "order-shipped-no-items", "view": "mail.order-shipped", "data": {"orderId": 7, "customer": "Zé", "url": "https://shop.example.com/orders/7", "items": [], "note": None}},
    {"id": "buttons", "view": "mail.buttons", "data": {"url": "https://example.com/a?b=1&c=2"}},
    {"id": "plain-markdown", "view": "mail.plain-markdown", "data": {"name": "Ana", "count": 3}},
    {"id": "localized", "view": "mail.plain-markdown", "locale": "pt", "data": {"name": "Ana", "count": 1}},
]

lang = {
    "en": {},
    "pt": {
        "Hello!": "Olá!",
        "Whoops!": "Opa!",
        "Regards,": "Atenciosamente,",
        "All rights reserved.": "Todos os direitos reservados.",
        "If you're having trouble clicking the \":actionText\" button, copy and paste the URL below\ninto your web browser:": "Se tiver problemas ao clicar no botão \":actionText\", copie e cole o URL abaixo\nno seu navegador:",
        "Hello :name": "Olá :name",
    },
}

cases = {
    "app": {"name": "LaraNet Mail", "url": "http://localhost:8080"},
    "lang": lang,
    "markdown": [{"id": k, "text": v} for k, v in markdown.items()],
    "inline": [{"id": i, "html": h, "css": c} for i, h, c in inline],
    "notifications": [{"id": i, "locale": l, "calls": c} for i, l, c in notifications],
    "strip_tags": [{"id": k, "text": v} for k, v in strip_tags.items()],
    "mailables": mailables,
}
with open(os.path.join(here, "cases.json"), "w", encoding="utf-8") as f:
    json.dump(cases, f, ensure_ascii=False, indent=2)
    f.write("\n")
print(f"cases.json: {len(markdown)} markdown, {len(inline)} inline, {len(notifications)} notifications, {len(strip_tags)} strip_tags, {len(mailables)} mailables")
