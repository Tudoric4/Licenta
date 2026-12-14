using Licenta.Core.Camera;

namespace Licenta.Tests.Camera;

public sealed class NetworkCameraAddressTests
{
    [Theory]
    [InlineData("rtsp://192.168.1.50/stream", "rtsp://192.168.1.50:554/stream")]
    [InlineData("rtsp://192.168.1.50:8554/live/ch1?profile=main", "rtsp://192.168.1.50:8554/live/ch1?profile=main")]
    [InlineData("RTSP://Camera-1.Line.Local", "rtsp://camera-1.line.local:554/")]
    [InlineData("rtsps://cam.example:322/a", "rtsps://cam.example:322/a")]
    [InlineData("rtsps://cam.example/a", "rtsps://cam.example:322/a")]
    [InlineData("  rtsp://10.0.0.7:554/h264  ", "rtsp://10.0.0.7:554/h264")]
    [InlineData("rtsp://[fe80::1]:554/x", "rtsp://[fe80::1]:554/x")]
    [InlineData("rtsp://host/a%20b", "rtsp://host:554/a%20b")]
    [InlineData("rtsp://host/a.b/c..d/.hidden/...", "rtsp://host:554/a.b/c..d/.hidden/...")]
    [InlineData("rtsp://host/live?file=../x&y=./z", "rtsp://host:554/live?file=../x&y=./z")]
    [InlineData("rtsp://host/cam/realmonitor?channel=1&subtype=0", "rtsp://host:554/cam/realmonitor?channel=1&subtype=0")]
    public void An_rtsp_address_is_accepted_in_its_canonical_form(string typed, string canonical)
    {
        Assert.True(NetworkCameraAddress.TryParse(typed, out var address));

        Assert.Equal(canonical, address.Text);
        Assert.Equal(canonical, address.ToString());

        // The canonical form is stable: parsing it again changes nothing.
        Assert.True(NetworkCameraAddress.TryParse(address.Text, out var again));
        Assert.Equal(address, again);
        Assert.Equal(address.GetHashCode(), again.GetHashCode());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("192.168.1.50")]
    [InlineData("0")]
    [InlineData("camera")]
    [InlineData("C:\\videos\\clip.mp4")]
    [InlineData("/dev/video0")]
    [InlineData("clip.mp4")]
    [InlineData("file:///C:/videos/clip.mp4")]
    [InlineData("http://192.168.1.50/stream")]
    [InlineData("https://192.168.1.50/stream")]
    [InlineData("rtmp://192.168.1.50/stream")]
    [InlineData("udp://239.0.0.1:1234")]
    [InlineData("concat:a.mp4|b.mp4")]
    [InlineData("rtsp:192.168.1.50/stream")]
    [InlineData("rtsp:/192.168.1.50/stream")]
    [InlineData("rtsp://")]
    [InlineData("rtsp:///stream")]
    [InlineData("rtsp://host:0/stream")]
    [InlineData("rtsp://host:70000/stream")]
    [InlineData("rtsp://host:abc/stream")]
    [InlineData("rtsp://user@host/stream")]
    [InlineData("rtsp://user:secret@host/stream")]
    [InlineData("rtsp://:secret@host/stream")]
    [InlineData("rtsp://host/stream#part")]
    [InlineData("rtsp://host/a b")]
    [InlineData("rtsp://host/a\tb")]
    [InlineData("rtsp://host/a\nb")]
    [InlineData("rtsp://host/a\0b")]
    [InlineData("rtsp://host\\share/a")]
    [InlineData("rtsp://host/a|b")]
    [InlineData("rtsp://host/a\"b")]
    [InlineData("rtsp://ho st/a")]
    [InlineData("xrtsp://host/a")]
    [InlineData("rtsp://ho\u200bst/a")]
    [InlineData("rtsp://host/a\u200eb")]
    [InlineData("rtsp://\ufeffhost/a")]
    [InlineData("rtsp://[fe80::1%25eth0]/a")]
    [InlineData("rtsp://[fe80::1%eth0]/a")]
    [InlineData("rtsp://ho%73t/a")]
    [InlineData("rtsp://host%2fx/a")]
    [InlineData("rtsp://host/a/../b")]
    [InlineData("rtsp://host/../b")]
    [InlineData("rtsp://host/a/./b")]
    [InlineData("rtsp://host/a/..")]
    [InlineData("rtsp://host/%2e%2e/b")]
    [InlineData("rtsp://host/a/%2E/b")]
    [InlineData("rtsp://host/.%2e/b")]
    [InlineData("rtspx://host/a")]
    public void Anything_else_is_refused(string? typed)
    {
        Assert.False(NetworkCameraAddress.TryParse(typed, out var address));
        Assert.Null(address);
    }

    [Fact]
    public void An_address_over_the_length_limit_is_refused()
    {
        var prefix = "rtsp://host:554/";
        var atLimit = prefix + new string('a', NetworkCameraAddress.MaxLength - prefix.Length);
        var over = atLimit + "a";

        Assert.True(NetworkCameraAddress.TryParse(atLimit, out var accepted));
        Assert.Equal(NetworkCameraAddress.MaxLength, accepted.Text.Length);
        Assert.False(NetworkCameraAddress.TryParse(over, out _));
    }

    [Fact]
    public void The_parts_of_an_address_are_exposed()
    {
        Assert.True(NetworkCameraAddress.TryParse("rtsp://Cam.Local:8554/live?x=1", out var address));

        Assert.Equal("rtsp", address.Scheme);
        Assert.Equal("cam.local", address.Host);
        Assert.Equal(8554, address.Port);
        Assert.Equal("/live?x=1", address.PathAndQuery);
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("", "", true)]
    [InlineData("admin", null, true)]
    [InlineData("admin", "", true)]
    [InlineData("admin", "p@ss:word/with?odd#chars", true)]
    [InlineData(null, "secret", false)]
    [InlineData("", "secret", false)]
    [InlineData("ad min", "secret", false)]
    [InlineData("ad\nmin", "secret", false)]
    [InlineData("admin", "se\0cret", false)]
    [InlineData("admin", "se\ncret", false)]
    public void Credentials_are_a_user_name_with_an_optional_password(string? userName, string? password, bool valid)
    {
        Assert.Equal(valid, NetworkCameraAddress.AreValidCredentials(userName, password));
    }

    [Fact]
    public void Credentials_over_the_length_limits_are_refused()
    {
        var longestUser = new string('u', NetworkCameraAddress.MaxUserNameLength);
        var longestPassword = new string('p', NetworkCameraAddress.MaxPasswordLength);

        Assert.True(NetworkCameraAddress.AreValidCredentials(longestUser, longestPassword));
        Assert.False(NetworkCameraAddress.AreValidCredentials(longestUser + "u", longestPassword));
        Assert.False(NetworkCameraAddress.AreValidCredentials(longestUser, longestPassword + "p"));
    }

    [Fact]
    public void The_connection_address_carries_the_credentials_escaped()
    {
        Assert.True(NetworkCameraAddress.TryParse("rtsp://10.0.0.7:8554/live?x=1", out var address));

        Assert.Equal("rtsp://10.0.0.7:8554/live?x=1", address.ToConnectionAddress(null, null));
        Assert.Equal("rtsp://10.0.0.7:8554/live?x=1", address.ToConnectionAddress(string.Empty, string.Empty));
        Assert.Equal("rtsp://admin@10.0.0.7:8554/live?x=1", address.ToConnectionAddress("admin", null));
        Assert.Equal("rtsp://admin:secret@10.0.0.7:8554/live?x=1", address.ToConnectionAddress("admin", "secret"));

        // Nothing in a user name or a password can end the user part early or start another host.
        var hostile = address.ToConnectionAddress("a@b", "p@evil.example:1/x?y#z w");
        Assert.Equal("rtsp://a%40b:p%40evil.example%3A1%2Fx%3Fy%23z%20w@10.0.0.7:8554/live?x=1", hostile);
        Assert.True(Uri.TryCreate(hostile, UriKind.Absolute, out var uri));
        Assert.Equal("10.0.0.7", uri.Host);
        Assert.Equal(8554, uri.Port);
    }

    [Fact]
    public void The_connection_address_refuses_credentials_that_are_not_valid()
    {
        Assert.True(NetworkCameraAddress.TryParse("rtsp://host/a", out var address));

        Assert.Throws<ArgumentException>(() => address.ToConnectionAddress(null, "secret"));
        Assert.Throws<ArgumentException>(() => address.ToConnectionAddress("ad min", "secret"));
    }

    [Fact]
    public void The_address_never_shows_credentials()
    {
        Assert.True(NetworkCameraAddress.TryParse("rtsp://host/a", out var address));
        _ = address.ToConnectionAddress("admin", "secret");

        Assert.DoesNotContain("secret", address.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("admin", address.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("rtsp://host:554/a", "rtsp://host/b?x=1", true)]
    [InlineData("rtsp://HOST/a", "rtsp://host/a", true)]
    [InlineData("rtsp://host:554/a", "rtsp://host:8554/a", false)]
    [InlineData("rtsp://host/a", "rtsp://other/a", false)]
    [InlineData("rtsp://host:322/a", "rtsps://host:322/a", false)]
    public void Two_addresses_share_an_endpoint_when_scheme_host_and_port_agree(string first, string second, bool same)
    {
        Assert.True(NetworkCameraAddress.TryParse(first, out var a));
        Assert.True(NetworkCameraAddress.TryParse(second, out var b));

        Assert.Equal(same, a.HasSameEndpoint(b));
        Assert.Equal(same, b.HasSameEndpoint(a));
    }

    [Fact]
    public void A_camera_source_keeps_the_local_index_in_range()
    {
        Assert.Equal(0, CameraSource.Local(-5).DeviceIndex);
        Assert.Equal(3, CameraSource.Local(3).DeviceIndex);
        Assert.Equal(CameraSource.MaxDeviceIndex, CameraSource.Local(int.MaxValue).DeviceIndex);
        Assert.Equal(CameraKind.Local, CameraSource.Local(1).Kind);
        var id = Guid.NewGuid();
        Assert.Equal(CameraKind.Network, CameraSource.Network(id).Kind);
        Assert.Equal(id, CameraSource.Network(id).NetworkId);
        Assert.Equal(Guid.Empty, CameraSource.Local(1).NetworkId);
        Assert.Equal(CameraSource.Local(2), CameraSource.Local(2));
        Assert.Equal(CameraSource.Network(id), CameraSource.Network(id));
        Assert.NotEqual(CameraSource.Network(id), CameraSource.Network(Guid.NewGuid()));
        Assert.NotEqual(CameraSource.Local(0), CameraSource.Network(id));
    }

    [Fact]
    public void An_open_result_has_a_session_exactly_when_it_is_opened()
    {
        var session = new Fakes.FakeCameraSession();

        Assert.Same(session, CameraOpenResult.Opened(session).Session);
        Assert.Equal(CameraOpenStatus.Opened, CameraOpenResult.Opened(session).Status);
        Assert.Null(CameraOpenResult.Failed(CameraOpenStatus.Unreachable).Session);
        Assert.Throws<ArgumentNullException>(() => CameraOpenResult.Opened(null!));
    }
}
