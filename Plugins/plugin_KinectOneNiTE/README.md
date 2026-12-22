<h1 dir=auto>
<b>Kinect One (NiTE)</b>
<a style="color:#9966cc;" href="https://github.com/KinectToVR/AME2">Amethyst</a>
<text>device plugin</text>
</h1>

## **License**
This project is licensed under the MIT License (see [LICENSE.md](LICENSE.md)).

## **Overview**
Cross-platform implementation of the `ITrackingDevice` interface providing Amethyst (AME2) support for the Xbox One Kinect (v2) using OpenNI2 + NiTE2:
- **Windows**: uses OpenNI2's built-in `Kinect2` driver backed by the Kinect for Windows SDK 2.0.
- **Linux**: uses `libfreenect2`'s `freenect2-openni2` driver alongside the `meruune`/`korejan` OpenNI2 fork.
