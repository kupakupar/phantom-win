using System;
using System.Drawing;
using System.Windows.Forms;
using Fixture.Shared;

namespace Fixture.WinForms;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        FixtureOptions options = FixtureOptions.Parse(args, "Fixture.WinForms");
        Win32SharedInterop.ApplyProcessDpiMode(options.DpiMode);

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        EventLogWriter eventLogger = new(options.EventsFile);
        using WinFormsLifecycleHost host = new(options, eventLogger, h => new WinFormsFixtureForm(h));
        return host.Run();
    }
}

internal sealed class WinFormsFixtureForm : Form
{
    private readonly WinFormsLifecycleHost _host;
    private readonly Font _uiFont;
    private readonly Label _lblCount;
    private readonly Label _lblActionStatus;
    private int _clickCount;

    public WinFormsFixtureForm(WinFormsLifecycleHost host)
    {
        _host = host;
        _host.ConfigureInitialGeometry(this);

        _uiFont = new Font("Microsoft YaHei UI", 10f, FontStyle.Regular, GraphicsUnit.Point);
        Font = _uiFont;

        Button btnSubmit = new()
        {
            Name = "btnSubmit",
            Text = "提交",
            AccessibleName = "提交",
            Location = new Point(16, 16),
            Size = new Size(96, 32)
        };
        _lblCount = new Label
        {
            Name = "lblCount",
            Text = "count:0",
            AccessibleName = "count:0",
            AutoSize = true,
            Location = new Point(124, 23)
        };
        Button btnDelete = new()
        {
            Name = "btnDelete",
            Text = "删除",
            AccessibleName = "删除",
            Location = new Point(230, 16),
            Size = new Size(96, 32)
        };
        _lblActionStatus = new Label
        {
            Name = "lblActionStatus",
            Text = "action:ready",
            AccessibleName = "action:ready",
            AutoSize = true,
            Location = new Point(338, 23)
        };

        Label lblInput = new()
        {
            Name = "lblInput",
            Text = "输入框:",
            AutoSize = true,
            Location = new Point(16, 65)
        };
        TextBox txtInput = new()
        {
            Name = "txtInput",
            AccessibleName = "输入框",
            Text = string.Empty,
            Multiline = false,
            Location = new Point(88, 61),
            Size = new Size(280, 26)
        };

        Label lblPwd = new()
        {
            Name = "lblPassword",
            Text = "密码:",
            AutoSize = true,
            Location = new Point(16, 101)
        };
        TextBox txtPassword = new()
        {
            Name = "txtPassword",
            AccessibleName = "密码框",
            UseSystemPasswordChar = true,
            Text = "P@ssw0rd",
            Multiline = false,
            Location = new Point(88, 97),
            Size = new Size(280, 26)
        };

        CheckBox chkOption = new()
        {
            Name = "chkOption",
            Text = "启用选项",
            AccessibleName = "启用选项",
            AutoSize = true,
            Location = new Point(16, 136)
        };

        ComboBox cmbOptions = new()
        {
            Name = "cmbOptions",
            AccessibleName = "下拉框",
            DropDownStyle = ComboBoxStyle.DropDownList,
            Location = new Point(16, 170),
            Size = new Size(180, 28)
        };
        cmbOptions.Items.AddRange(["选项A", "选项B", "选项C"]);
        cmbOptions.SelectedIndex = 0;

        ListBox lstItems = new()
        {
            Name = "lstItems",
            AccessibleName = "列表框",
            Location = new Point(16, 210),
            Size = new Size(180, 110)
        };
        lstItems.Items.AddRange(["项目1", "项目2", "项目3"]);
        lstItems.SelectedIndex = 0;

        Panel pnlScroll = new()
        {
            Name = "pnlScroll",
            AccessibleName = "滚动面板",
            AutoScroll = true,
            BorderStyle = BorderStyle.FixedSingle,
            Location = new Point(220, 170),
            Size = new Size(220, 150)
        };

        for (int i = 1; i <= 12; i++)
        {
            int index = i;
            Button scrollItem = new()
            {
                Name = $"btnScrollItem{index}",
                Text = $"滚动项{index}",
                AccessibleName = $"滚动项{index}",
                Location = new Point(8, 8 + ((index - 1) * 34)),
                Size = new Size(176, 28)
            };
            scrollItem.Click += (_, _) => _lblActionStatus.Text = $"action:scroll-item-{index}";
            pnlScroll.Controls.Add(scrollItem);
        }

        btnSubmit.Click += (_, _) =>
        {
            _clickCount++;
            _lblCount.Text = $"count:{_clickCount}";
            _lblCount.AccessibleName = _lblCount.Text;
            _host.TriggerPrimaryInvoke();
        };

        btnDelete.Click += (_, _) =>
        {
            _lblActionStatus.Text = "action:deleted";
            _lblActionStatus.AccessibleName = _lblActionStatus.Text;
        };

        Controls.AddRange(
        [
            btnSubmit,
            _lblCount,
            btnDelete,
            _lblActionStatus,
            lblInput,
            txtInput,
            lblPwd,
            txtPassword,
            chkOption,
            cmbOptions,
            lstItems,
            pnlScroll
        ]);
    }

    protected override bool ShowWithoutActivation => true;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _host.HandleShown(this);
    }

    protected override void WndProc(ref Message m)
    {
        _host.HandleWndProc(this, ref m);
        base.WndProc(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _uiFont.Dispose();
        }

        base.Dispose(disposing);
    }
}
