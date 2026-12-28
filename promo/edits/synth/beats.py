import numpy as np,subprocess as sp,imageio_ffmpeg as ff
a=np.frombuffer(sp.check_output([ff.get_ffmpeg_exe(),'-loglevel','error','-i','../Conexy-v2.mp4','-ac','1','-ar','12000','-f','f32le','-']),np.float32)[:587*400].reshape(-1,400)
x=np.linalg.norm(np.fft.rfft(a)[:,1:5],axis=1)
print([i for i in range(80,580) if x[i]==max(x[i-5:i+6]) and x[i]>np.percentile(x,65)])
