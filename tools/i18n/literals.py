"""找出 C# 源码里含中日文字符的字符串字面量（跳过注释；插值里的嵌套引号算在外层那一个里）。"""
import re
CJK = re.compile(r'[\u3000-\u303f\u4e00-\u9fff\uff00-\uffef]')

def _string(s, i):
    """s[i] 起是一个字符串字面量（可带 $ @ 前缀），返回结束位置"""
    j = i; dollar = verb = False
    while s[j] in '$@': dollar |= s[j] == '$'; verb |= s[j] == '@'; j += 1
    if s.startswith('"""', j): return s.index('"""', j + 3) + 3
    j += 1
    while True:
        c = s[j]
        if dollar and c == '{':
            if s[j + 1] == '{': j += 2; continue
            d = 1; j += 1
            while d:
                if s[j] == '"' or s[j] in '$@' and s[j + 1] in '"$@': j = _string(s, j); continue
                if s[j] == "'": j = s.index("'", j + 2) + 1; continue
                d += (s[j] == '{') - (s[j] == '}'); j += 1
            continue
        if c == '\\' and not verb: j += 2; continue
        if c == '"':
            if verb and s[j + 1:j + 2] == '"': j += 2; continue
            return j + 1
        j += 1

def literals(s):
    i, n = 0, len(s)
    while i < n:
        if s.startswith('//', i): i = s.find('\n', i); i = n if i < 0 else i
        elif s.startswith('/*', i): i = s.index('*/', i) + 2
        elif s[i] == "'": i = s.index("'", i + (3 if s[i + 1] == '\\' else 2)) + 1
        elif s[i] == '"' or s[i] in '$@' and s[i + 1] in '"$@':
            j = _string(s, i)
            if CJK.search(s[i:j]): yield i, j
            i = j
        else: i += 1
