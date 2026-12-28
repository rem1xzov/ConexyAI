import cv2 as c,numpy as np,os
def path(i):return os.path.expanduser('~/Downloads/document_527823170401472745%d.mp4'%i)
if __name__=='__main__':
 for i in [6,7,9]:
  v=c.VideoCapture(path(i));n=int(v.get(7));print(i,v.get(3),v.get(4),n,v.get(5));a=[]
  for j in range(12):
   v.set(1,int(n*(j+.45)/12));f=v.read()[1];a.append(c.resize(f,(128,200)))
  c.imwrite(str(i)+'.jpg',np.vstack([np.hstack(a[:6]),np.hstack(a[6:])]))
