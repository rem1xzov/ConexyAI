from new import *
a=np.loadtxt('track2.txt');v=c.VideoCapture('Duel.mp4');out=[]
for j in range(656):
 f=v.read()[1]
 if j in [159,225,226,291,349,351,358,*range(360,368),372,373,389,390,399,404,405,412,417,428,440,442,461,462,463,470,*range(496,505),572,573,574,577,581,584,644,645,650,655]:
  im=c.resize(f,(118,122));c.putText(im,str(j),(1,11),0,.37,(0,255,255));out.append(im)
while len(out)%8:out.append(im)
c.imwrite('duelcheck.jpg',np.vstack([np.hstack(out[k:k+8]) for k in range(0,len(out),8)]))
v=c.VideoCapture('Lineup.mp4');v.set(1,575)
for j in range(575,636):
 f=v.read()[1];g=f[245:330,303:465];print(j,g.min(),end=' ') if g.min()<180 else None
 if j==587:c.imwrite('w.png',g)

