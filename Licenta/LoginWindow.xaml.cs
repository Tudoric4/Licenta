using System.Windows;
using Licenta.Services;

namespace Licenta
{
    public partial class LoginWindow : Window
    {
        private readonly AuthService _auth = new();

        public LoginWindow()
        {
            InitializeComponent();
            txtUser.Focus();
        }

        private async void btnLogin_Click(object sender, RoutedEventArgs e)
        {
            string user = txtUser.Text.Trim();
            string pass = txtPass.Password;

            if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass))
            {
                ArataEroare("Completează utilizatorul și parola.");
                return;
            }

            btnLogin.IsEnabled = false;
            try
            {
                var (status, userInfo) = await _auth.LoginAsync(user, pass);

                switch (status)
                {
                    case LoginStatus.Success:
                        var main = new MainWindow();
                        main.Show();
                        Close();
                        break;
                    case LoginStatus.LockedOut:
                        ArataEroare("Prea multe încercări eșuate. Încearcă din nou peste 15 minute.");
                        break;
                    default:
                        ArataEroare("Utilizator sau parolă incorectă.");
                        break;
                }
            }
            catch (Exception ex)
            {
                ArataEroare("Nu m-am putut conecta la baza de date: " + ex.Message);
            }
            finally
            {
                btnLogin.IsEnabled = true;
                txtPass.Clear();
            }
        }

        private void ArataEroare(string mesaj)
        {
            lblEroare.Text = mesaj;
            lblEroare.Visibility = Visibility.Visible;
        }
    }
}