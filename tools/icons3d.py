# Usage: python tools/icons3d.py frontend/assets/icons3d.js [preview.html]
# Sanjeevani 3D module icons: original clay-style SVGs (gradients, highlights, soft shadows). 64x64 each.
import colorsys, json

def hx(c): c=c.lstrip('#'); return tuple(int(c[i:i+2],16)/255 for i in (0,2,4))
def tohex(t): return '#'+''.join(f'{max(0,min(255,round(v*255))):02X}' for v in t)
def light(c, f): r,g,b=hx(c); return tohex((r+(1-r)*f, g+(1-g)*f, b+(1-b)*f))
def dark(c, f): r,g,b=hx(c); return tohex((r*(1-f), g*(1-f), b*(1-f)))

class Icon:
    def __init__(s, key): s.key=key; s.defs=[]; s.body=[]; s.n=0
    def gid(s): s.n+=1; return f'c3{s.key}{s.n}'
    def lin(s, c, l=.38, d=.28, x1=.15, y1=0, x2=.85, y2=1):
        i=s.gid(); s.defs.append(f'<linearGradient id="{i}" x1="{x1}" y1="{y1}" x2="{x2}" y2="{y2}"><stop offset="0" stop-color="{light(c,l)}"/><stop offset=".55" stop-color="{c}"/><stop offset="1" stop-color="{dark(c,d)}"/></linearGradient>'); return f'url(#{i})'
    def vlin(s, c, l=.3, d=.25): return s.lin(c,l,d,.5,0,.5,1)
    def hlin(s, c, l=.3, d=.25): return s.lin(c,l,d,0,.5,1,.5)
    def rad(s, c, l=.6, d=.3, cx=.35, cy=.3):
        i=s.gid(); s.defs.append(f'<radialGradient id="{i}" cx="{cx}" cy="{cy}" r=".75"><stop offset="0" stop-color="{light(c,l)}"/><stop offset=".5" stop-color="{c}"/><stop offset="1" stop-color="{dark(c,d)}"/></radialGradient>'); return f'url(#{i})'
    def add(s, x): s.body.append(x)
    def gloss(s, cx, cy, rx, ry, o=.55, rot=0):
        s.add(f'<ellipse cx="{cx}" cy="{cy}" rx="{rx}" ry="{ry}" fill="#fff" opacity="{o}" transform="rotate({rot} {cx} {cy})" filter="url(#c3b1)"/>')
    def svg(s):
        defs=''.join(s.defs)
        return (f'<svg class="i3d" viewBox="0 0 64 64" aria-hidden="true" focusable="false"><defs>{defs}</defs>'
                f'<ellipse cx="32" cy="58.5" rx="21" ry="3.6" fill="#0B1B2B" opacity=".22" filter="url(#c3b2)"/>'
                f'<g filter="url(#c3s)">{"".join(s.body)}</g></svg>')

# Shared filters: one hidden <svg> on the page (FILTERS below).
FILTERS = ('<svg width="0" height="0" style="position:absolute" aria-hidden="true"><defs>'
  '<filter id="c3b1" x="-50%" y="-50%" width="200%" height="200%"><feGaussianBlur stdDeviation=".9"/></filter>'
  '<filter id="c3b2" x="-50%" y="-200%" width="200%" height="500%"><feGaussianBlur stdDeviation="1.6"/></filter>'
  '<filter id="c3s" x="-20%" y="-20%" width="140%" height="150%"><feDropShadow dx="0" dy="1.6" stdDeviation="1.3" flood-color="#0B1B2B" flood-opacity=".28"/></filter>'
  '</defs></svg>')

def rr(x,y,w,h,r,fill,extra=''): return f'<rect x="{x}" y="{y}" width="{w}" height="{h}" rx="{r}" fill="{fill}" {extra}/>'
def circ(cx,cy,r,fill,extra=''): return f'<circle cx="{cx}" cy="{cy}" r="{r}" fill="{fill}" {extra}/>'
def path(d,fill,extra=''): return f'<path d="{d}" fill="{fill}" {extra}/>'
def line(d,stroke,w,extra=''): return f'<path d="{d}" fill="none" stroke="{stroke}" stroke-width="{w}" stroke-linecap="round" stroke-linejoin="round" {extra}/>'
def cross(i, cx, cy, size, c):
    a=size/2; t=size*.32
    i.add(path(f'M{cx-t/2} {cy-a}h{t}v{a-t/2}h{a-t/2}v{t}h{-(a-t/2)}v{a-t/2}h{-t}v{-(a-t/2)}h{-(a-t/2)}v{-t}h{a-t/2}z', i.lin(c,.35,.2)))

TEAL='#14A38B'; BLUE='#2F80ED'; RED='#E5484D'; GOLD='#F5A524'; PURPLE='#7C5CFC'; PINK='#E5487A'; GREEN='#2FB36B'; SLATE='#64748B'; CREAM='#F4F1EA'; WHITE='#F8FAFC'; ORANGE='#F2762E'; NAVY='#1E3A8A'; KRAFT='#C8925A'; CYAN='#12B5CB'; BROWN='#8B5A3C'

icons={}
def icon(key):
    def deco(f): i=Icon(key); f(i); icons[key]=i.svg(); return f
    return deco

@icon('front-office')
def _(i):
    i.add(rr(28,10,24,17,3,i.lin('#334155'))); i.add(rr(30.5,12.5,19,12,1.5,i.lin(BLUE,.5,.2))); i.gloss(35,15,4,1.6,.5)
    i.add(rr(38,27,4,5,1,i.vlin('#475569')))
    i.add(rr(6,33,52,8,4,i.vlin(CREAM,.4,.15)))
    i.add(rr(9,38,46,16,4,i.lin(TEAL)))
    i.add(rr(13,43,38,2.4,1.2,light(TEAL,.35),'opacity=".7"'))
    i.add(path('M12 33a7 7 0 0 1 14 0z',i.rad(GOLD,.6,.25))); i.add(rr(17.5,24,3,3,1.5,dark(GOLD,.2))); i.gloss(16,29,2.2,1.4,.7)
    i.gloss(18,35,8,1.4,.6)

@icon('queue')
def _(i):
    for x,y,s,c in ((14,22,.82,SLATE),(25,18,.92,BLUE),(40,13,1,TEAL)):
        r=5.5*s; i.add(circ(x+6*s, y+r, r, i.rad(light(c,.15))))
        i.add(path(f'M{x} {y+2*r+20*s}v-{6*s}a{6*s} {6*s} 0 0 1 {12*s} 0v{6*s}z', i.lin(c)))
        i.gloss(x+4.2*s, y+r-2*s, 1.8*s, 1.2*s, .7)
    i.add(rr(44,38,14,12,3.5,i.lin(GOLD,.4,.25))); i.add(path('M48.5 44h5M51 41.5v5','none','stroke="#fff" stroke-width="2.2" stroke-linecap="round"'))

@icon('plans')
def _(i):
    i.add(rr(8,16,40,28,5,i.lin(BLUE),'transform="rotate(-8 28 30)"'))
    i.add(rr(14,20,42,30,5,i.lin(light(BLUE,.75),.5,.12)))
    i.add(rr(14,26,42,6,0,light(BLUE,.45)))
    i.add(path('M42 46c-6-4-9-7-9-10a4 4 0 0 1 9-1.8A4 4 0 0 1 51 36c0 3-3 6-9 10z',i.lin(RED,.4,.2)))
    i.add(rr(19,37,12,2.4,1.2,light(SLATE,.4))); i.add(rr(19,41.5,8,2.4,1.2,light(SLATE,.55))); i.gloss(24,22,8,1.3,.8)

@icon('physician')
def _(i):
    g=i.lin('#2B3442',.35,.2)
    i.add(line('M19 9v11a11 11 0 0 0 22 0V9',g,4.2)); i.add(line('M30 31v8a9 9 0 0 0 18 0v-4',g,4.2))
    for x in (19,41): i.add(circ(x,8,3,i.rad('#94A3B8')))
    i.add(circ(48,30,7.5,i.rad('#CBD5E1',.6,.3))); i.add(circ(48,30,4.6,i.rad(TEAL,.5,.2))); i.gloss(46,27.5,2.2,1.3,.8)

@icon('nursing')
def _(i):
    i.add(path('M8 38c0-12 10.7-21 24-21s24 9 24 21l-3 6H11z',i.lin(WHITE,.3,.14)))
    i.add(path('M11 44h42l-2 5H13z',i.vlin(TEAL)))
    cross(i,32,31,13,RED); i.gloss(20,25,7,2,.8,-25)

@icon('emergency')
def _(i):
    for d in ('M32 4v5','M14 11l3.5 3.5','M50 11l-3.5 3.5','M6 27h5','M53 27h5'): i.add(line(d,GOLD,3))
    i.add(path('M16 42V30a16 16 0 0 1 32 0v12z',i.rad(RED,.55,.28,.35,.25)))
    i.add(rr(10,42,44,10,4,i.vlin('#334155')))
    i.add(rr(14,45.5,36,2.5,1.25,'#64748B'))
    i.gloss(25,24,4,7,.6,-25)

@icon('icu')
def _(i):
    i.add(rr(6,10,46,34,6,i.lin('#334155'))); i.add(rr(10,14,38,26,3.5,i.lin('#0F2E2A',.3,.3)))
    i.add(line('M12 28h8l3-8 5 15 4-10 2 3h12',i.hlin('#3BE0A8',.2,.1),2.6))
    i.add(rr(24,44,10,6,1,i.vlin('#475569'))); i.add(rr(18,49,22,4,2,i.vlin('#64748B')))
    i.add(path('M48 56c-7-4.6-10.5-8.2-10.5-11.6a4.6 4.6 0 0 1 10.5-2 4.6 4.6 0 0 1 10.5 2c0 3.4-3.5 7-10.5 11.6z',i.lin(RED,.4,.2)))
    i.gloss(44,44,2,1.3,.8); i.gloss(18,16,7,1.2,.35)

@icon('ot')
def _(i):
    i.add(line('M32 4v10',i.hlin('#94A3B8'),4))
    for cx,c in ((20,'#CBD5E1'),(44,'#CBD5E1')):
        i.add(path(f'M{cx-14} 30a14 14 0 0 1 28 0z',i.rad(c,.6,.35,.4,.2)))
        i.add(rr(cx-15,29,30,5,2.5,i.vlin('#94A3B8')))
        i.add(path(f'M{cx-10} 34h20l-3 3h-14z',light(GOLD,.55)))
    i.add(line('M20 16h24',i.hlin('#94A3B8'),4))
    cone=i.gid(); i.defs.append(f'<linearGradient id="{cone}" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#FFE9A8" stop-opacity=".95"/><stop offset="1" stop-color="#FFF6D6" stop-opacity="0"/></linearGradient>')
    i.add(path('M10 37l-5 19h54l-5-19z',f'url(#{cone})'))
    i.gloss(16,21,4,2,.6,-20); i.gloss(40,21,4,2,.6,-20)

@icon('daycare')
def _(i):
    i.add(rr(30,4,4,6,2,'#94A3B8'))
    i.add(rr(19,9,26,30,7,i.lin(light(CYAN,.55),.4,.1),'opacity=".95"'))
    i.add(path('M19 24h26v8a7 7 0 0 1-7 7H26a7 7 0 0 1-7-7z',i.lin(CYAN,.3,.2)))
    i.add(rr(23,14,10,2.2,1.1,'#fff','opacity=".8"')); i.add(rr(23,18,7,2.2,1.1,'#fff','opacity=".6"'))
    i.add(rr(29,39,6,6,2,'#94A3B8'))
    i.add(line('M32 45v5',light(CYAN,.3),2.4)); i.add(path('M32 51c-2.6 3.2-2.6 6 0 6s2.6-2.8 0-6z',i.lin(CYAN,.3,.2)))
    i.gloss(25,13,3,6,.55,-10)

@icon('adt')
def _(i):
    i.add(rr(6,16,6,32,3,i.vlin('#475569'))); i.add(rr(52,26,6,22,3,i.vlin('#475569')))
    i.add(rr(8,32,48,9,3,i.vlin(WHITE,.3,.15)))
    i.add(rr(11,25,15,9,4.5,i.lin(WHITE,.4,.15)))
    i.add(path('M24 30h28a4 4 0 0 1 4 4v3H24z',i.lin(BLUE)))
    i.add(rr(8,40,48,5,2.5,i.vlin('#64748B')))
    for x in (14,50): i.add(circ(x,50,3.3,i.rad('#334155',.4)))
    i.gloss(16,27,4,1.4,.8); i.gloss(36,31.5,9,1,.5)

@icon('diet')
def _(i):
    i.add(path('M6 36h52a26 18 0 0 1-52 0z',i.lin(WHITE,.3,.18)))
    i.add(path('M6 36h52',None if False else 'none','stroke="#CBD5E1" stroke-width="1"'))
    i.add(circ(26,30,9,i.rad(RED,.55,.25))); i.add(circ(39,31,7.5,i.rad(GREEN,.55,.25))); i.add(circ(32,24,7,i.rad(GOLD,.55,.2)))
    i.add(path('M26 21c0-3 1.5-5 4-6',None or 'none','stroke="#7A4B2A" stroke-width="1.8" stroke-linecap="round"'))
    i.add(path('M30 15c3-1 6 0 7 3-3 1-6 0-7-3z',i.lin(GREEN)))
    i.gloss(22,27,2.4,1.6,.8); i.gloss(36,28,2,1.3,.8); i.gloss(29.5,21,2,1.3,.8); i.gloss(18,42,8,2,.45)

@icon('housekeeping')
def _(i):
    i.add(path('M24 20h12l4 6v26a4 4 0 0 1-4 4H24a4 4 0 0 1-4-4V26z',i.lin(TEAL)))
    i.add(rr(22,34,16,12,2,light(TEAL,.7),'opacity=".9"'))
    i.add(path('M24 20V12h14l6 4v4h-6v-2h-6v2z',i.lin(WHITE,.3,.2)))
    i.add(rr(20,10,6,5,2,i.lin(WHITE,.3,.2)))
    for cx,cy,r in ((50,22,4),(54,30,2.8),(47,30,2),(12,16,3)): i.add(circ(cx,cy,r,i.rad(light(CYAN,.6),.7,.1),'opacity=".85"'))
    i.gloss(24,30,1.6,7,.6)

@icon('sample')
def _(i):
    i.add(rr(6,30,52,8,3,i.vlin(PURPLE)))
    for x,c,h in ((13,RED,14),(25,BLUE,10),(37,GOLD,16),(49,GREEN,12)):
        i.add(rr(x-3.5,8,7,44,3.5,i.hlin('#E2E8F0',.5,.08),'opacity=".95"'))
        i.add(rr(x-3.5,52-h-4,7,h+4,3.5,i.hlin(c,.3,.15)))
        i.add(rr(x-4.5,6,9,4,2,i.vlin(dark(c,.1))))
        i.gloss(x-1.4,22,.9,7,.8)
    i.add(rr(6,40,52,6,3,i.vlin(dark(PURPLE,.1))))

@icon('lab')
def _(i):
    i.add(path('M26 6h12v4h-2v12l14 24a6 6 0 0 1-5 9H19a6 6 0 0 1-5-9l14-24V10h-2z',i.lin('#E2E8F0',.5,.12),'opacity=".96"'))
    i.add(path('M20.5 36h23l6.5 11a5 5 0 0 1-4.3 7.5H18.3A5 5 0 0 1 14 47z',i.lin(PURPLE,.35,.2)))
    for cx,cy,r in ((28,44,2.2),(36,48,1.6),(32,40,1.3),(40,6,0)): 
        if r: i.add(circ(cx,cy,r,'#fff','opacity=".55"'))
    i.add(rr(25,5,14,4,2,i.vlin('#94A3B8')))
    i.gloss(25,28,1.4,8,.7,30)

@icon('radiology')
def _(i):
    i.add(path('M32 6a22 22 0 1 1 0 44a22 22 0 1 1 0-44zm0 11a11 11 0 1 0 0 22a11 11 0 1 0 0-22z',i.lin(WHITE,.25,.2),'fill-rule="evenodd"'))
    i.add(path('M32 17a11 11 0 1 1 0 22a11 11 0 1 1 0-22z',i.rad('#1E293B',.3,.3)))
    i.add(path('M32 6a22 22 0 0 1 22 22h-5a17 17 0 0 0-17-17z',i.lin(BLUE),'opacity=".9"'))
    i.add(rr(2,40,60,7,3.5,i.vlin('#94A3B8'))); i.add(rr(4,37,34,5,2.5,i.vlin(BLUE)))
    i.gloss(20,14,6,2,.7,-35)

@icon('bloodbank')
def _(i):
    i.add(path('M30 4C22 16 13 25 13 36a17 17 0 0 0 34 0C47 25 38 16 30 4z',i.lin(RED,.4,.3)))
    i.gloss(22,32,3,7,.6,20)
    i.add(circ(46,44,10,i.rad(WHITE,.4,.15))); cross(i,46,44,11,RED)

@icon('billing')
def _(i):
    i.add(path('M12 6h30v44l-3.75-3-3.75 3-3.75-3-3.75 3-3.75-3-3.75 3-3.75-3L12 50z',i.lin(WHITE,.3,.15)))
    for y,w in ((14,22),(20,16),(26,20),(32,12)): i.add(rr(17,y,w,2.6,1.3,'#CBD5E1'))
    for k in range(4):
        y=50-k*4.2; i.add(path(f'M36 {y}a12 4 0 0 0 24 0v-3.6a12 4 0 0 0-24 0z',i.lin(GOLD,.3,.25)))
    i.add(path('M36 37.4a12 4 0 1 0 24 0a12 4 0 1 0-24 0z',i.rad(GOLD,.55,.2)))
    i.gloss(44,36.5,4,1.1,.8)

@icon('claims')
def _(i):
    i.add(path('M32 5l21 7v15c0 14-9 23-21 29C20 50 11 41 11 27V12z',i.lin(BLUE,.4,.28)))
    i.add(path('M32 10l16 5.4v11.6c0 11-6.8 18.2-16 23z',dark(BLUE,.12),'opacity=".35"'))
    i.add(line('M22 30l7 7 13-14','#fff',5)); i.gloss(21,16,5,2,.6,-25)

@icon('payout')
def _(i):
    i.add(rr(10,14,36,22,4,i.lin(GREEN),'transform="rotate(-10 28 25)"'))
    i.add(rr(6,22,48,30,6,i.lin(BROWN,.35,.25)))
    i.add(path('M40 32h16a3 3 0 0 1 3 3v8a3 3 0 0 1-3 3H40a7 7 0 0 1 0-14z',i.lin(dark(BROWN,.05),.3,.3)))
    i.add(circ(42,39,3.4,i.rad(GOLD,.6,.2)))
    i.add(circ(16,50,8,i.rad(GOLD,.6,.25))); i.add(circ(16,50,5,'none','stroke="#fff" stroke-opacity=".5" stroke-width="1.2"'))
    i.gloss(18,25,9,1.4,.4)

@icon('pharmacy')
def _(i):
    i.add(rr(30,14,24,38,6,i.lin(ORANGE,.35,.22),'opacity=".96"'))
    i.add(rr(28,8,28,9,3,i.vlin(WHITE,.3,.2)))
    i.add(rr(34,26,16,16,2.5,i.lin(WHITE,.3,.1))); cross(i,42,34,9,TEAL)
    i.add(f'<g transform="rotate(-40 18 40)">{rr(4,34,28,12,6,i.hlin(WHITE,.3,.15))}{path("M18 34h8a6 6 0 0 1 0 12h-8z",i.lin(RED,.35,.2))}</g>')
    i.add(circ(15,22,6,i.rad('#A5B4FC',.6,.25))); i.add(rr(11,21.4,8,1.3,.6,'#fff','opacity=".7"'))
    i.gloss(34,20,1.4,6,.6)

@icon('inventory')
def _(i):
    def box(x,y,w,h,c):
        i.add(rr(x,y,w,h,2.5,i.lin(c,.3,.22))); i.add(rr(x+w/2-3,y,6,h*.45,0,light(c,.35),'opacity=".9"')); i.add(rr(x+3,y+h-7,10,3,1,'#fff','opacity=".55"'))
    box(18,8,24,18,KRAFT); box(6,28,24,24,dark(KRAFT,.05)); box(32,28,26,24,light(KRAFT,.08)); i.gloss(24,11,5,1,.5)

@icon('cssd')
def _(i):
    for d in ('M20 12c-3-3 3-5 0-8','M32 12c-3-3 3-5 0-8','M44 12c-3-3 3-5 0-8'): i.add(line(d,'#94A3B8',2.6,'opacity=".8"'))
    i.add(rr(8,16,48,38,7,i.lin('#CBD5E1',.45,.25)))
    i.add(circ(28,35,12,i.rad('#64748B',.3,.3))); i.add(circ(28,35,8.5,i.rad(light(CYAN,.4),.6,.3)))
    i.add(rr(44,22,6,6,3,i.rad(GREEN,.6,.2))); i.add(rr(44,32,6,6,3,i.rad(GOLD,.6,.2))); i.add(rr(43,42,8,8,2,i.lin('#475569')))
    i.gloss(24,31,3,1.6,.8); i.gloss(18,19,10,1.3,.6)

@icon('assets')
def _(i):
    i.add(path('M10 18a6 6 0 0 1 6-6h22l16 16-22 22-16-16V18z',i.lin(GOLD,.35,.22),'transform="rotate(8 32 32)"'))
    i.add(circ(20,22,4,'#fff','opacity=".9"')); i.add(circ(20,22,2.2,dark(GOLD,.3)))
    i.add(f'<g transform="rotate(-37 33 34)">'+''.join(rr(24+k*2.4,30,1.3 if k%3 else 2,10,.5,'#3B2A06','opacity=".75"') for k in range(8))+'</g>')
    i.gloss(18,15,5,1.5,.6,-15)

@icon('maint')
def _(i):
    i.add(path('M44 6a12 12 0 0 0-11 16L8 47a5 5 0 0 0 7 7l25-25a12 12 0 0 0 16-11l-7 4-6-2-2-6z',i.lin('#94A3B8',.45,.3)))
    i.add(circ(12,50,2.2,'#475569'))
    i.add(f'<g transform="rotate(45 40 40)">{rr(37,24,6,20,2,i.hlin(GOLD,.3,.2))}{rr(36,44,8,14,3,i.hlin(RED,.3,.2))}</g>')
    i.gloss(42,11,3,1.4,.7,-30)

@icon('mrd')
def _(i):
    i.add(path('M6 14a4 4 0 0 1 4-4h14l5 5h25a4 4 0 0 1 4 4v29a4 4 0 0 1-4 4H10a4 4 0 0 1-4-4z',i.lin(dark(GOLD,.15),.25,.25)))
    i.add(rr(12,12,38,30,2,i.lin(WHITE,.2,.1),'transform="rotate(-4 31 27)"'))
    for y in (18,23,28): i.add(rr(17,y,22,2.2,1.1,'#CBD5E1','transform="rotate(-4 31 27)"'))
    i.add(path('M4 26a4 4 0 0 1 4-4h48a4 4 0 0 1 4 4l-2 20a4 4 0 0 1-4 4H10a4 4 0 0 1-4-4z',i.lin(GOLD,.4,.22)))
    i.gloss(18,27,9,1.4,.6)

@icon('quality')
def _(i):
    i.add(path('M20 34l-6 22 9-4 5 8 4-20z',i.lin(BLUE))); i.add(path('M44 34l6 22-9-4-5 8-4-20z',i.lin(dark(BLUE,.1))))
    pts=[]
    import math
    for k in range(24):
        r=20 if k%2==0 else 17.5; a=math.pi*2*k/24
        pts.append(f'{32+r*math.cos(a):.2f} {26+r*math.sin(a):.2f}')
    i.add(path('M'+'L'.join(pts)+'z',i.lin(GOLD,.35,.25)))
    i.add(circ(32,26,12.5,i.rad(GOLD,.5,.25)))
    i.add(path('M32 18.5l2.3 4.8 5.2.7-3.8 3.6.9 5.2-4.6-2.5-4.6 2.5.9-5.2-3.8-3.6 5.2-.7z','#fff','opacity=".92"'))
    i.gloss(25,19,4,1.6,.7,-30)

@icon('reports')
def _(i):
    i.add(rr(4,48,56,6,3,i.vlin('#CBD5E1')))
    for x,h,c in ((10,16,TEAL),(22,26,BLUE),(34,20,PURPLE),(46,34,GOLD)):
        i.add(rr(x,48-h,9,h,2.5,i.hlin(c,.3,.2))); i.gloss(x+2.5,48-h+6,1,3,.6)
    i.add(line('M12 26l12-9 12 6 14-13',i.hlin(RED,.2,.1),2.8)); 
    for cx,cy in ((12,26),(24,17),(36,23),(50,10)): i.add(circ(cx,cy,2.6,i.rad(RED,.6,.2)))

@icon('studio')
def _(i):
    i.add(rr(6,8,46,40,6,i.lin(WHITE,.3,.15)))
    i.add(path('M6 14a6 6 0 0 1 6-6h34a6 6 0 0 1 6 6v2H6z',i.vlin(PURPLE)))
    for cx,c in ((11,RED),(16,GOLD),(21,GREEN)): i.add(circ(cx,12,1.6,c))
    i.add(rr(11,21,16,11,2,i.lin(light(BLUE,.2)))); i.add(rr(30,21,17,4,2,'#CBD5E1')); i.add(rr(30,28,12,4,2,'#CBD5E1'))
    i.add(rr(11,36,36,6,2,i.lin(light(TEAL,.25))))
    i.add(f'<g transform="rotate(40 48 44)">{rr(44,26,8,26,2,i.hlin(GOLD,.3,.2))}{path("M44 52h8l-4 8z",i.vlin(CREAM))}{rr(44,22,8,5,2,i.hlin(PINK,.3,.2))}</g>')
    i.gloss(20,23,4,1.2,.7)

@icon('admin')
def _(i):
    import math
    pts=[]
    for k in range(8):
        c=math.pi*2*k/8
        for da,r in ((-0.36,17.5),(-0.2,23),(0.2,23),(0.36,17.5)):
            pts.append(f'{30+r*math.cos(c+da):.2f} {30+r*math.sin(c+da):.2f}')
    i.add(path('M'+'L'.join(pts)+'z',i.lin('#94A3B8',.45,.3),'stroke-linejoin="round"'))
    i.add(circ(30,30,15,i.rad('#CBD5E1',.5,.3)))
    i.add(circ(30,30,7,i.rad('#475569',.3,.3)))
    i.add(circ(47,46,11,i.rad(TEAL,.5,.25)))
    i.add(circ(47,42.5,3.4,'#fff')); i.add(path('M40.5 52.5a6.5 5 0 0 1 13 0z','#fff'))
    i.gloss(22,21,5,2,.6,-35)


# ---------------- screen pictures (module boards)
@icon('idcard')
def _(i):
    i.add(rr(6,14,52,36,6,i.lin(BLUE,.35,.25)))
    i.add(rr(6,14,52,9,0,dark(BLUE,.12),'opacity=".5"'))
    i.add(rr(11,27,16,18,4,i.lin(WHITE,.3,.12)))
    i.add(circ(19,33,4,i.rad('#F1C27D',.4,.2))); i.add(path('M12.5 45a6.5 6 0 0 1 13 0z',i.lin(TEAL)))
    for y,w in ((29,22),(35,17),(41,20)): i.add(rr(31,y,w,3,1.5,'#fff','opacity=".85"'))
    i.add(circ(50,48,8,i.rad(GREEN,.5,.2))); i.add(path('M50 44v8M46 48h8','none','stroke="#fff" stroke-width="2.6" stroke-linecap="round"'))
    i.gloss(18,17,9,1.4,.5)

@icon('search')
def _(i):
    i.add(f'<g transform="rotate(45 44 44)">{rr(40,34,9,24,4.5,i.hlin("#334155",.35,.2))}{rr(39,32,11,5,2,i.hlin("#94A3B8",.4,.2))}</g>')
    i.add(circ(26,26,19,i.rad('#CBD5E1',.5,.3)))
    i.add(circ(26,26,14,i.rad(light(CYAN,.55),.6,.15,.4,.35),'opacity=".95"'))
    i.add(circ(26,23.5,4.6,i.rad('#F1C27D',.4,.2))); i.add(path('M17.5 35a8.5 8 0 0 1 17 0z',i.lin(TEAL)))
    i.gloss(19,17,5,2.4,.85,-35)

@icon('calendar')
def _(i):
    i.add(rr(6,10,48,44,7,i.lin(WHITE,.25,.16)))
    i.add(path('M6 17a7 7 0 0 1 7-7h34a7 7 0 0 1 7 7v6H6z',i.vlin(RED,.3,.2)))
    for x in (17,43): i.add(rr(x-2.5,5,5,10,2.5,i.vlin('#475569')))
    for r_ in range(3):
        for c_ in range(4):
            x=12+c_*10; y=28+r_*8
            i.add(rr(x,y,6,5,1.5,i.lin(TEAL) if (r_,c_)==(1,2) else '#E2E8F0'))
    i.add(circ(50,48,10,i.rad(BLUE,.5,.25))); i.add(path('M50 42.5V48l3.6 2.4','none','stroke="#fff" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round"'))
    i.gloss(22,13,10,1.2,.45)

@icon('users')
def _(i):
    for cx,cy,c,s in ((14,32,PURPLE,.8),(50,32,BLUE,.8),(32,27,TEAL,1)):
        i.add(path(f'M{cx-12*s} 54v-{8*s}a{12*s} {11*s} 0 0 1 {24*s} 0v{8*s}z',i.lin(c)))
        i.add(circ(cx,cy,7.5*s,i.rad('#F1C27D',.45,.2)))
        i.gloss(cx-2.6*s,cy-3*s,2.2*s,1.4*s,.6)

@icon('approve')
def _(i):
    i.add(rr(10,10,38,46,6,i.lin(KRAFT,.35,.25)))
    i.add(rr(14,15,30,37,3,i.lin(WHITE,.2,.1)))
    i.add(rr(21,6,16,9,3,i.vlin('#64748B')))
    for y,w in ((22,20),(28,16),(34,18)): i.add(rr(18,y,w,2.6,1.3,'#CBD5E1'))
    i.add(circ(46,44,12,i.rad(GREEN,.5,.25))); i.add(line('M40.5 44.5l4 4 7.5-8','#fff',3.4))
    i.gloss(42,37,3.4,1.6,.7,-30)

@icon('money')
def _(i):
    i.add(rr(6,20,46,26,4,i.lin(GREEN,.35,.25),'transform="rotate(-6 29 33)"'))
    i.add(rr(8,24,46,26,4,i.lin(light(GREEN,.15),.35,.2)))
    i.add(circ(31,37,7,'none','stroke="#fff" stroke-opacity=".7" stroke-width="2"'))
    i.add(rr(12,28,6,3,1.5,'#fff','opacity=".6"')); i.add(rr(44,43,6,3,1.5,'#fff','opacity=".6"'))
    for k in range(3):
        y=55-k*4; i.add(path(f'M40 {y}a10 3.4 0 0 0 20 0v-3a10 3.4 0 0 0-20 0z',i.lin(GOLD,.3,.25)))
    i.add(path('M40 43a10 3.4 0 1 0 20 0a10 3.4 0 1 0-20 0z',i.rad(GOLD,.55,.2)))

@icon('printer')
def _(i):
    i.add(rr(17,6,30,16,2,i.lin(WHITE,.2,.1)))
    i.add(rr(6,18,52,26,7,i.lin('#475569',.35,.3)))
    i.add(rr(6,18,52,6,3,light('#475569',.3),'opacity=".6"'))
    i.add(circ(49,27,2.4,i.rad(GREEN,.6,.2)))
    i.add(rr(14,36,36,4,2,'#1E293B'))
    i.add(path('M17 38h30v16a3 3 0 0 1-3 3H20a3 3 0 0 1-3-3z',i.lin(WHITE,.2,.12)))
    for y,w in ((44,20),(49,14)): i.add(rr(22,y,w,2.4,1.2,'#CBD5E1'))
    i.gloss(18,21,10,1.4,.5)

@icon('doc')
def _(i):
    i.add(path('M12 6h26l12 12v36a4 4 0 0 1-4 4H12a4 4 0 0 1-4-4V10a4 4 0 0 1 4-4z',i.lin(WHITE,.25,.14)))
    i.add(path('M38 6v8a4 4 0 0 0 4 4h8z',i.lin('#CBD5E1',.3,.2)))
    for y,w,c in ((24,28,'#CBD5E1'),(30,22,'#CBD5E1'),(36,26,'#CBD5E1')): i.add(rr(15,y,w,2.8,1.4,c))
    i.add(rr(15,44,16,6,3,i.lin(BLUE)))
    i.gloss(18,11,8,1.3,.5)

@icon('cart')
def _(i):
    i.add(line('M4 10h8l6 30h30',i.hlin('#475569'),4))
    i.add(path('M14 16h44l-5 20H18z',i.lin(BLUE,.35,.22)))
    i.add(rr(22,8,12,12,2,i.lin(KRAFT,.3,.22))); i.add(rr(34,4,14,16,2,i.lin(light(KRAFT,.1),.3,.2)))
    for cx in (22,44): i.add(circ(cx,48,4.6,i.rad('#334155',.4,.25)))
    i.gloss(24,20,8,1.4,.5)

@icon('clipboard')
def _(i):
    i.add(rr(10,10,40,46,6,i.lin(TEAL,.35,.25)))
    i.add(rr(14,15,32,37,3,i.lin(WHITE,.2,.1)))
    i.add(rr(22,6,16,9,3,i.vlin('#64748B')))
    for k,y in enumerate((22,30,38)):
        i.add(rr(18,y,4,4,1.2,i.lin(GREEN if k<2 else '#CBD5E1'))); i.add(rr(25,y+.8,16,2.6,1.3,'#CBD5E1'))
    i.add(f'<g transform="rotate(40 50 44)">{rr(46,26,7,26,2,i.hlin(GOLD,.3,.2))}{path("M46 52h7l-3.5 7z",i.vlin(CREAM))}</g>')
    i.gloss(18,12,7,1.2,.5)

@icon('qrscan')
def _(i):
    i.add(rr(16,4,32,56,7,i.lin('#1E293B',.35,.25)))
    i.add(rr(19,9,26,44,3.5,i.lin(WHITE,.15,.08)))
    for x,y in ((22,13),(34,13),(22,25)):
        i.add(rr(x,y,8,8,1.5,'#1E293B')); i.add(rr(x+2.4,y+2.4,3.2,3.2,.6,'#fff'))
    for x,y in ((34,25),(38,29),(34,33),(26,35),(22,39),(30,41),(38,39)): i.add(rr(x,y,3.4,3.4,.6,'#1E293B'))
    i.add(rr(14,26,36,2.2,1.1,RED,'opacity=".85"'))
    i.add(rr(28,55,8,2,1,'#64748B'))
    i.add(circ(50,48,8,i.rad(ORANGE,.5,.2))); i.add(path('M46.5 48h7M50 44.5l3.5 3.5-3.5 3.5','none','stroke="#fff" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"'))
    i.gloss(22,9,4,1.2,.35)

@icon('percent')
def _(i):
    i.add(path('M30 4l26 26-24 24L6 28V6z',i.lin(PINK,.35,.25)))
    i.add(circ(16,15,3.6,'#fff','opacity=".9"'))
    i.add(line('M24 40l14-14','#fff',3.2)); i.add(circ(26,30,3,'none','stroke="#fff" stroke-width="2.6"')); i.add(circ(36,37,3,'none','stroke="#fff" stroke-width="2.6"'))
    i.gloss(17,10,5,1.6,.55,-30)

@icon('crm')
def _(i):
    i.add(rr(28,6,30,22,6,i.lin(TEAL)))
    i.add(path('M35 28l-3 7 10-7z',dark(TEAL,.2)))
    i.add(path('M43 23c-4.5-3-7-5.4-7-8a3 3 0 0 1 7-1.4A3 3 0 0 1 50 15c0 2.6-2.5 5-7 8z','#fff','opacity=".95"'))
    i.gloss(36,10,7,1.4,.6)
    i.add(rr(5,35,7,10,2.5,i.vlin(SLATE)))
    i.add(path('M12 35l18-10v30L12 45z',i.lin(ORANGE,.4,.25)))
    i.add(path('M30 25c3 0 5 6.7 5 15s-2 15-5 15z',i.lin(dark(ORANGE,.15),.3,.3)))
    i.add(rr(14,45,5,11,2,i.vlin('#334155')))
    i.gloss(19,34,6,1.3,.6,-28)

# module icon keys -> same icons (for screens that only know the icon key)
ALIAS={'desk':'front-office','steth':'physician','nurse':'nursing','er':'emergency','icu':'icu','ot':'ot','bed':'adt','broom':'housekeeping','tube':'sample','scan':'radiology',
       'blood':'bloodbank','bill':'billing','claim':'claims','pill':'pharmacy','box':'inventory','steam':'cssd','wrench':'maint','folder':'mrd','shield':'quality','chart':'reports','gear':'admin','plan':'plans','megaphone':'crm'}
out = ('/* Sanjeevani: 3D module icons (original artwork, generated by tools/icons3d.py). window.HMIS_ICONS3D[moduleId or iconKey] = SVG. */\n'
       '(function () {\n  const I = ' + json.dumps(icons, indent=0) + ';\n'
       '  const A = ' + json.dumps(ALIAS) + ';\n'
       '  Object.keys(A).forEach((k) => { if (!I[k]) I[k] = I[A[k]]; });\n'
       '  const FILTERS = ' + json.dumps(FILTERS) + ';\n'
       '  window.HMIS_ICONS3D = I;\n'
       '  /** The 3D icon of a module (by id, then by icon key), or "" if there is none. The shared blur and shadow filters are added to the page once. */\n'
       '  window.HMIS_ICON3D = function (id, key) {\n'
       '    if (!document.getElementById("c3filters")) { const d = document.createElement("div"); d.id = "c3filters"; d.innerHTML = FILTERS; (document.body || document.documentElement).appendChild(d); }\n'
       '    return I[id] || I[key] || "";\n  };\n})();\n')
import sys
open(sys.argv[1],'w').write(out)
# preview page
html='<html><body style="font-family:sans-serif;background:#F3F5F8;display:grid;grid-template-columns:repeat(8,120px);gap:14px;padding:20px">'+FILTERS+''.join(f'<div style="background:#fff;border-radius:16px;padding:10px;text-align:center;box-shadow:0 4px 14px rgba(0,0,0,.08)"><div style="width:84px;height:84px;margin:auto">{v.replace("<svg ","<svg width=\"84\" height=\"84\" ")}</div><div style="font-size:11px">{k}</div></div>' for k,v in icons.items())+'</body></html>'
open(sys.argv[2],'w').write(html) if len(sys.argv) > 2 else None
print(len(icons), 'icons', len(out)//1024, 'KB')
