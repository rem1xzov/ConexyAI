from new import *
v=c.VideoCapture(path(792));a=[];b=[]
for j in range(656):
 f=v.read()[1]
 if j%6==0:b.append(c.resize(f[610:],(130,26)))
 if 130<=j<=180 and j%10==0:a.append(c.resize(f[540:],(335,96)))
c.imwrite('letters.jpg',np.vstack(a));c.imwrite('bottom.jpg',np.vstack([np.hstack(b[i:i+10]) for i in range(0,110,10)]))
v=c.VideoCapture('Lineup.mp4');v.set(1,574);c.imwrite('line.jpg',v.read()[1][200:376,230:538])
